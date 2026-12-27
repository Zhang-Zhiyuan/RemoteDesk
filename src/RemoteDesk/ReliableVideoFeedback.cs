using System.Buffers.Binary;
using System.Diagnostics;

namespace RemoteDesk;

// Receivers report their coalescing delay using Stopwatch. A coarse TickCount64
// can advance by zero during a 14 ms delay and make the last cumulative ACK
// look impossible, permanently consuming the sender's remaining credit.
internal static class VideoFeedbackClock
{
    internal static long NowMilliseconds => MillisecondsAt(Stopwatch.GetTimestamp());
    internal static long MillisecondsAt(long timestamp) =>
        Stopwatch.GetElapsedTime(0, timestamp).Ticks / TimeSpan.TicksPerMillisecond;
}

// Negotiated TCP-only records. Sequence/cumulative wire bytes belong to one
// authenticated connection, independent of capture target and encoder restarts.
internal sealed record ReliableVideoReceipt(long Sequence, long WireBytes, int AckDelayMilliseconds = 0)
{
    internal long ReceivedAtTimestamp { get; init; }
}

internal static class ReliableVideoFeedbackProtocol
{
    internal const int ReceiptIntervalMilliseconds = 20;
    internal const int SequenceBytes = 8;
    internal const int ReceiptBytes = 32;
    internal const int FrameOverhead = 25 + RemoteMessageCodec.VideoFrameHeaderLength + SequenceBytes;

    internal static byte[] EncodeReceipt(ReliableVideoReceipt receipt)
    {
        if (receipt.Sequence <= 0 || receipt.WireBytes <= 0 || receipt.AckDelayMilliseconds is < 0 or > 500)
            throw new InvalidDataException("Invalid video receipt.");
        byte[] bytes = new byte[ReceiptBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x31465652); // RVF1
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), receipt.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), receipt.WireBytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), receipt.AckDelayMilliseconds);
        return bytes;
    }

    internal static ReliableVideoReceipt DecodeReceipt(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ReceiptBytes || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x31465652 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != 0 || BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]) != 0)
            throw new InvalidDataException("Invalid video receipt envelope.");
        var receipt = new ReliableVideoReceipt(BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]));
        if (receipt.Sequence <= 0 || receipt.WireBytes <= 0 || receipt.AckDelayMilliseconds is < 0 or > 500)
            throw new InvalidDataException("Invalid video receipt.");
        return receipt;
    }

    internal static (long Sequence, RemoteFrame Frame) DecodeFrame(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length <= SequenceBytes + RemoteMessageCodec.VideoFrameHeaderLength)
            throw new InvalidDataException("Incomplete tracked video frame.");
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
        if (sequence <= 0) throw new InvalidDataException("Invalid video sequence.");
        RemoteFrame frame = RemoteMessageCodec.DecodeVideoFrame(payload[SequenceBytes..]);
        if (frame.Encoding != RemoteFrameEncoding.H264AnnexB || !frame.Flags.HasFlag(RemoteFrameFlags.KeyFrame))
            throw new InvalidDataException("Tracked video requires independent H.264 frames.");
        return (sequence, frame);
    }
}

internal readonly record struct RelayRateSample(
    int Receipts, int Rejected, double PeakRoundTripMs, double PeakQueueMs, bool Fresh)
{
    internal bool Congested => PeakQueueMs >= ReliableVideoSendWindow.QueueBudgetMilliseconds ||
        PeakRoundTripMs >= 150 || Rejected >= 3;
}

internal readonly record struct ReliableVideoWindowDiagnostics(
    double LastRoundTripMilliseconds, long PendingBytes, int PendingFrames, long DroppedFrames,
    long NewReceipts, long? LastReceiptAgeMilliseconds, long OldestPendingMilliseconds);

// Receiver-confirmed credit, not writes into the first relay hop. Keep capture
// running and discard unsent independent frames when credit is exhausted. No
// sleep, codec restart, quality reduction or delayed frame queue is introduced.
internal sealed class ReliableVideoSendWindow
{
    internal const int MaximumFrames = 128;
    internal const int MaximumWindowBytes = 8 * 1024 * 1024;
    internal const double QueueBudgetMilliseconds = 60;
    private readonly object _gate = new();
    private readonly Queue<Sent> _pending = new();
    private sealed record Sent(long Sequence, long TotalBytes, int Bytes, long At, bool StartedEmpty);
    private long _sequence, _sentBytes, _ackedBytes, _lastAckAt, _lastReductionAt = long.MinValue / 2;
    private double _windowBytes, _minimumRtt = double.MaxValue, _lastRtt, _nextSendAt;
    private int _isolatedSamples;
    private double _isolatedMinimum = double.MaxValue;
    private long _dropped;
    private double _deliveryFloor = double.PositiveInfinity;
    private int _deliverySamples;
    private long _lastAgedDrop = -1;
    private long _ackedAtDenial;
    private CancellationTokenSource? _creditSignal;
    private int _rateReceipts, _rateRejected;
    private double _peakRtt, _peakQueue;
    private long _diagnosticReceipts;

    // Diagnostics and rate control sample at different times. Read one coherent
    // snapshot without consuming the pacing or delivery evidence.
    internal ReliableVideoWindowDiagnostics TakeDiagnostics(long now)
    {
        lock (_gate)
        {
            var snapshot = new ReliableVideoWindowDiagnostics(
                _lastRtt, _sentBytes - _ackedBytes, _pending.Count, _dropped, _diagnosticReceipts,
                _ackedBytes == 0 ? null : Math.Max(0, now - _lastAckAt),
                _pending.TryPeek(out var first) ? Math.Max(0, now - first.At) : 0);
            _diagnosticReceipts = 0;
            return snapshot;
        }
    }

    // Separate from the conservative one-frame delivery floor used for resolution.
    // Never infer a good route from a fast write to the local relay socket.
    internal RelayRateSample TakeRelayRateSample(long now)
    {
        lock (_gate)
        {
            double pendingAge = _pending.TryPeek(out var first) ? Math.Max(0, now - first.At) : 0;
            var sample = new RelayRateSample(_rateReceipts, _rateRejected,
                Math.Max(_peakRtt, pendingAge), Math.Max(_peakQueue, pendingAge - _minimumRtt),
                _rateReceipts > 0 && now - _lastAckAt is >= 0 and <= 250);
            _rateReceipts = _rateRejected = 0;
            _peakRtt = _peakQueue = 0;
            return sample;
        }
    }

    // Each confirmed frame crossed the whole route during its own round trip.
    // This intentionally underestimates capacity on long-RTT paths. ACK bursts
    // or a quick write into the first relay hop cannot inflate this estimate.
    internal (double BitsPerSecond, bool QueueDelayed) TakeDeliverySample(long now)
    {
        lock (_gate)
        {
            double sample = _deliverySamples >= 3 && now - _lastAckAt is >= 0 and <= 250 ? _deliveryFloor : 0;
            bool delayed = _lastAgedDrop >= 0 && now - _lastAgedDrop is >= 0 and <= 1000;
            _deliverySamples = 0; _deliveryFloor = double.PositiveInfinity;
            _lastAgedDrop = -1;
            return (sample, delayed);
        }
    }

    internal long PendingBytes { get { lock (_gate) return _sentBytes - _ackedBytes; } }
    internal int PendingFrames { get { lock (_gate) return _pending.Count; } }
    internal long DroppedFrames { get { lock (_gate) return _dropped; } }
    internal double LastRoundTripMilliseconds { get { lock (_gate) return _lastRtt; } }

    // A quiet WGC desktop has no new frames to wake the capture loop. Arm a
    // one-shot wake only after a denial, accounting for a receipt that raced
    // registration. Receipt progress is a hint, never a grant of credit.
    internal CancellationToken CreditAfterDenial()
    {
        lock (_gate)
        {
            if (_ackedBytes != _ackedAtDenial) return new CancellationToken(true);
            return (_creditSignal ??= new CancellationTokenSource()).Token;
        }
    }

    internal bool TryReserve(int bytes, long now, out long sequence, bool highRateTrial = false,
        bool retry = false)
    {
        if (bytes <= 0 || now < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (_gate)
        {
            sequence = 0;
            if (_windowBytes == 0) _windowBytes = Math.Min(MaximumWindowBytes, bytes * 2d);
            if (_pending.Count == 0 && _lastAckAt > 0 && now - _lastAckAt > Math.Max(1000, _minimumRtt * 3))
                _windowBytes = Math.Min(_windowBytes, bytes * 2d);
            bool aged = _minimumRtt != double.MaxValue && _pending.TryPeek(out var first) &&
                now - first.At > _minimumRtt + QueueBudgetMilliseconds;
            // Spread credit over a round trip rather than emitting an ACK burst.
            // Admission never sleeps or holds a frame; the capture loop keeps
            // producing fresh independent frames. A previously idle stream may
            // send immediately, with no accumulated catch-up allowance.
            bool paced = _pending.Count > 0 && now < _nextSendAt;
            // Bound the extra flight during a 45/60 Hz trial even when the
            // byte window grew very large on a previously fast connection.
            // The RTT estimate excludes coalescing time, but a receipt still
            // occupies credit until the viewer's next write. Allow one such
            // interval so that a 25 ms route can carry three frames in flight.
            bool trialFull = highRateTrial && _minimumRtt != double.MaxValue &&
                _pending.Count >= Math.Clamp(Math.Ceiling((_minimumRtt +
                    ReliableVideoFeedbackProtocol.ReceiptIntervalMilliseconds) * 60 / 1000), 2, 6);
            // Frames are indivisible: allow the last one to cross the soft
            // credit boundary, but never the hard byte/count bounds. Rounding
            // credit down to one whole frame can otherwise halve throughput.
            // One oversized keyframe may pass an empty window only.
            // Use a spare source frame to fill a missed slot only if the
            // receipt actually relieved pressure. On a saturated link, first
            // drain the backlog instead of advancing the next send into it.
            bool retryBacklog = retry && _pending.Count > 0 &&
                _lastRtt > _minimumRtt + QueueBudgetMilliseconds;
            if (trialFull || retryBacklog || _pending.Count >= MaximumFrames ||
                (_minimumRtt == double.MaxValue && _pending.Count >= 2) || (_pending.Count > 0 &&
                (aged || paced || bytes > _windowBytes || _sentBytes - _ackedBytes >= _windowBytes ||
                 _sentBytes - _ackedBytes + (long)bytes > MaximumWindowBytes)))
            {
                _dropped++;
                _ackedAtDenial = _ackedBytes;
                // Replacements in one target period count as a single lost
                // opportunity for congestion control, even on a faster source.
                if (!retry) _rateRejected++;
                _deliveryFloor = 0;
                if (aged) _lastAgedDrop = now;
                return false;
            }
            _sentBytes = checked(_sentBytes + bytes);
            sequence = checked(++_sequence);
            _pending.Enqueue(new(sequence, _sentBytes, bytes, now, _pending.Count == 0));
            _nextSendAt = _minimumRtt == double.MaxValue ? now :
                now + Math.Min(_minimumRtt, bytes * _minimumRtt / Math.Max(bytes, _windowBytes));
            return true;
        }
    }

    internal bool Observe(ReliableVideoReceipt receipt, long now)
    {
        CancellationTokenSource? signal;
        lock (_gate)
        {
            if (now < _lastAckAt || receipt.Sequence <= 0 || receipt.WireBytes <= _ackedBytes ||
                receipt.WireBytes > _sentBytes || receipt.AckDelayMilliseconds is < 0 or > 500) return false;
            Sent? exact = _pending.FirstOrDefault(x => x.Sequence == receipt.Sequence && x.TotalBytes == receipt.WireBytes);
            if (exact is null || now < exact.At || receipt.AckDelayMilliseconds > now - exact.At + 2) return false;
            _lastRtt = Math.Max(0, now - exact.At - receipt.AckDelayMilliseconds);
            _minimumRtt = Math.Min(_minimumRtt, _lastRtt);
            _rateReceipts++;
            _diagnosticReceipts++;
            _peakRtt = Math.Max(_peakRtt, _lastRtt);
            _peakQueue = Math.Max(_peakQueue, _lastRtt - _minimumRtt);
            long confirmedBytes = receipt.WireBytes - _ackedBytes;
            bool congested = _lastRtt > _minimumRtt + QueueBudgetMilliseconds;
            _deliverySamples++;
            _deliveryFloor = Math.Min(_deliveryFloor, _lastRtt > _minimumRtt + 12 ? 0 :
                exact.Bytes * 8000d / Math.Max(1, now - exact.At));
            // A slower path or a larger keyframe raises the irreducible
            // one-frame round trip too. Relearn only after three isolated
            // transmissions: all previous video was acknowledged before each
            // send, and no later video was queued. Never rebase from a backlog.
            if (congested && exact.StartedEmpty && _pending.Count == 1)
            {
                _isolatedMinimum = Math.Min(_isolatedMinimum, _lastRtt);
                if (++_isolatedSamples >= 3)
                {
                    _minimumRtt = _isolatedMinimum;
                    congested = _lastRtt > _minimumRtt + QueueBudgetMilliseconds;
                    // After proving the slower one-frame baseline, restore a
                    // two-frame pipeline rather than growing from stop/wait.
                    _windowBytes = Math.Min(MaximumWindowBytes, Math.Max(_windowBytes, exact.Bytes * 2d));
                    _isolatedSamples = 0; _isolatedMinimum = double.MaxValue;
                }
            }
            else { _isolatedSamples = 0; _isolatedMinimum = double.MaxValue; }
            if (congested)
            {
                // Coalesced/late ACKs from one congestion episode must not
                // collapse the window repeatedly before a round trip passes.
                if (now - _lastReductionAt >= Math.Max(100, _minimumRtt))
                {
                    _windowBytes = Math.Max(exact.Bytes, _windowBytes * .70);
                    _lastReductionAt = now;
                }
            }
            else
                _windowBytes = Math.Min(MaximumWindowBytes, _windowBytes + Math.Min(exact.Bytes, confirmedBytes * .5));
            _ackedBytes = receipt.WireBytes; _lastAckAt = now;
            while (_pending.TryPeek(out var item) && item.TotalBytes <= _ackedBytes) _pending.Dequeue();
            signal = _creditSignal;
            _creditSignal = null;
        }
        // No callback runs under the send-window lock. The linked reader owns
        // its registration and may still be attaching it when this is fired.
        signal?.Cancel();
        return true;
    }
}
