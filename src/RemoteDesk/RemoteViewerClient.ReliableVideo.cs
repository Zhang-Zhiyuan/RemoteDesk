using System.Diagnostics;
using System.Threading.Channels;

namespace RemoteDesk;

internal sealed partial class RemoteViewerClient
{
    private ReliableFeedbackOwner? _reliableFeedbackOwner;
    private sealed class ReliableFeedbackOwner(CancellationTokenSource connection)
    {
        internal CancellationTokenSource Connection { get; } = connection;
        internal long Sequence;
        internal long WireBytes;
        internal readonly Channel<ReliableVideoReceipt> Receipts = Channel.CreateBounded<ReliableVideoReceipt>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });

        // WaitToReadAsync guarantees one item for this sole reader. Take it only
        // under the write gate so a file upload cannot age the sequence or make
        // local queue time look like network RTT.
        internal void FinishReceipt(Span<byte> payload)
        {
            if (!Receipts.Reader.TryRead(out var latest))
                throw new InvalidDataException("Missing pending video receipt.");
            int delay = (int)Math.Clamp(Stopwatch.GetElapsedTime(latest.ReceivedAtTimestamp).TotalMilliseconds, 0, 500);
            ReliableVideoFeedbackProtocol.EncodeReceipt(latest with { AckDelayMilliseconds = delay }).AsSpan().CopyTo(payload);
        }
    }

    private void ReceiveTrackedVideoFrame(CancellationTokenSource owner, ReadOnlyMemory<byte> payload)
    {
        lock (_framePublishLock)
        {
            if (!IsCurrentConnection(owner)) return;
            if (!_remoteCapabilities.HasFlag(RemoteDeviceCapabilities.ReliableVideoFeedback))
                throw new InvalidDataException("Unnegotiated reliable video frame.");
            var (sequence, frame) = ReliableVideoFeedbackProtocol.DecodeFrame(payload);
            ReliableFeedbackOwner? feedback = _reliableFeedbackOwner;
            bool start = feedback is null || !ReferenceEquals(feedback.Connection, owner);
            if (start) _reliableFeedbackOwner = feedback = new(owner);
            if (sequence != feedback!.Sequence + 1)
                throw new InvalidDataException("Non-contiguous reliable video sequence.");
            feedback.Sequence = sequence;
            feedback.WireBytes = checked(feedback.WireBytes + payload.Length + 25);
            feedback.Receipts.Writer.TryWrite(new(sequence, feedback.WireBytes) { ReceivedAtTimestamp = Stopwatch.GetTimestamp() });
            if (start) _ = Task.Run(() => SendReliableVideoFeedbackAsync(feedback));
            PublishTcpVideoFrame(owner, frame);
        }
    }

    // At most one coalescing worker per connection. Network ACKs do not wait
    // for the UI, decoder or GPU, and never make the receive loop wait to send.
    private async Task SendReliableVideoFeedbackAsync(ReliableFeedbackOwner owner)
    {
        long lastSentAt = 0;
        TimeSpan minimumInterval = TimeSpan.FromMilliseconds(ReliableVideoFeedbackProtocol.ReceiptIntervalMilliseconds);
        try
        {
            CancellationToken token = owner.Connection.Token;
            byte[] envelope = new byte[ReliableVideoFeedbackProtocol.ReceiptBytes];
            Protocol.PayloadFinalizer finishReceipt = owner.FinishReceipt;
            while (await owner.Receipts.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                // An isolated frame frees the host's send window immediately. At high
                // frame rates take the newest cumulative receipt after the rate limit.
                if (lastSentAt != 0)
                {
                    TimeSpan remaining = minimumInterval - Stopwatch.GetElapsedTime(lastSentAt);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token).ConfigureAwait(false);
                }
                if (!IsCurrentConnection(owner.Connection) || token.IsCancellationRequested) return;
                if (!await SendControlAsync(envelope, owner.Connection,
                        MessageType.ReliableVideoFeedback, finalizePayload: finishReceipt).ConfigureAwait(false)) return;
                lastSentAt = Stopwatch.GetTimestamp();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
    }
}
