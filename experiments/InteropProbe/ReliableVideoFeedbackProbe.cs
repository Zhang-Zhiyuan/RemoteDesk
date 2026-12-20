using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RemoteDesk;

// Owned encrypted TCP streams only. Synthetic immutable frames; no capture,
// input, clipboard or installed-app changes.
internal static class ReliableVideoFeedbackProbe
{
    private enum Scenario { Shaped, Healthy, Fixed30, AdaptiveRelay }
    private const int LimitAt = 14, RestoreAt = 20, EndAt = 46;
    private const int SourceHz = 60, LimitedBytesPerSecond = 1024 * 1024;

    internal static async Task<int> RunAdaptiveAsync(string output, int receiptDelayMs)
    {
        if (receiptDelayMs is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(receiptDelayMs));
        // Give both independent bridges the same period of machine load.
        var pair = await Task.WhenAll(MeasureAsync(true, Scenario.Fixed30, receiptDelayMs),
            MeasureAsync(true, Scenario.AdaptiveRelay, receiptDelayMs));
        var fixed30 = pair[0];
        Program.Save(Path.Combine(output, "fixed30.json"), fixed30);
        var adaptive = pair[1];
        var result = new
        {
            scope = "Encrypted loopback TCP. Frame age spans scheduled generation to receipt, excluding capture, decode and display.",
            receiptDelayMs,
            sourceHz = SourceHz, limitAtSeconds = LimitAt, restoreAtSeconds = RestoreAt,
            durationSeconds = EndAt, limitedBytesPerSecond = LimitedBytesPerSecond, fixed30, adaptive
        };
        Program.Save(Path.Combine(output, "comparison.json"), result);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, Program.Json));
        return 0;
    }

    internal static async Task<int> RunAsync(string output, bool healthy = false)
    {
        var scenario = healthy ? Scenario.Healthy : Scenario.Shaped;
        var baseline = await MeasureAsync(false, scenario);
        Program.Save(Path.Combine(output, "baseline.json"), baseline);
        var feedback = await MeasureAsync(true, scenario);
        Program.Save(Path.Combine(output, "feedback.json"), feedback);
        var result = new { scope = healthy
            ? "Encrypted local TCP; 48 KiB synthetic independent frames at 30 Hz; no artificial shaping/delay. No capture/decode/display."
            : "Encrypted TCP through a shaped bridge; 48 KiB synthetic independent frames at 30 Hz; bandwidth 850/200/850 KiB/s; pipelined 300 ms receipt delay. Frame age excludes display/decode and is not a Europe measurement.", baseline, feedback };
        Program.Save(Path.Combine(output, "comparison.json"), result);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, Program.Json));
        return 0;
    }

    private static async Task<object> MeasureAsync(bool feedbackEnabled, Scenario scenario, int receiptDelayMs = 0)
    {
        bool comparison = scenario is Scenario.Fixed30 or Scenario.AdaptiveRelay;
        bool healthy = scenario == Scenario.Healthy;
        int duration = comparison ? EndAt : healthy ? 12 : 30;
        const int frameBytes = 48 * 1024;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(duration + 20));
        var token = deadline.Token;
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start(); second.Start();
        using var sender = new TcpClient(); using var bridgeOut = new TcpClient();
        await sender.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)first.LocalEndpoint).Port, token);
        using var bridgeIn = await first.AcceptTcpClientAsync(token);
        await bridgeOut.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)second.LocalEndpoint).Port, token);
        using var receiver = await second.AcceptTcpClientAsync(token);
        foreach (var client in new[] { sender, bridgeIn, bridgeOut, receiver }) RelayLoopbackPolicy.Configure(client);
        NetworkStream sendStream = sender.GetStream(), receiveStream = receiver.GetStream();
        NetworkStream bridgeInStream = bridgeIn.GetStream(), bridgeOutStream = bridgeOut.GetStream();
        var watch = new Stopwatch();
        if (!comparison) watch.Start();
        async Task Pump(NetworkStream source, NetworkStream target, bool shape)
        {
            using var limiter = comparison && shape ? new WindowsHighResolutionPacingWaiter() : null;
            long due = 0;
            byte[] buffer = new byte[16 * 1024];
            while (true)
            {
                var read = source.ReadAsync(buffer, token);
                bool waitedForBytes = !read.IsCompletedSuccessfully;
                int count = await read;
                if (count == 0) return;
                if (limiter != null && watch.Elapsed.TotalSeconds is >= LimitAt and < RestoreAt)
                {
                    // Schedule bytes cumulatively while busy. Do not bank unused bandwidth over a gap.
                    long now = Stopwatch.GetTimestamp();
                    if (due == 0 || waitedForBytes) due = now;
                    due += count * Stopwatch.Frequency / LimitedBytesPerSecond;
                    limiter.Wait(Stopwatch.GetElapsedTime(now, due), token);
                }
                else if (shape && scenario == Scenario.Shaped)
                {
                    int rate = watch.Elapsed.TotalSeconds is >= 8 and < 18 ? 200 * 1024 : 850 * 1024;
                    await Task.Delay(TimeSpan.FromSeconds(count / (double)rate), token);
                }
                await target.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        Task forward = Task.Run(async () => {
            await Pump(bridgeInStream, bridgeOutStream, true);
            bridgeOut.Client.Shutdown(SocketShutdown.Send);
        }, token);
        Task reverse = Pump(bridgeOutStream, bridgeInStream, false);
        Task<SecureSession?> authenticate = Protocol.AuthenticateServerAsync(sendStream, "owned-receipt-fixture", token);
        using SecureSession receiveSession = await Protocol.AuthenticateClientAsync(receiveStream, "owned-receipt-fixture", token);
        using SecureSession sendSession = await authenticate ?? throw new IOException("Authentication failed");
        using var sendGate = new SemaphoreSlim(1, 1); using var ackGate = new SemaphoreSlim(1, 1);
        var window = new ReliableVideoSendWindow();
        var pacer = scenario == Scenario.AdaptiveRelay
            ? new ReliableH264FramePacer(60, true, adaptiveRelay: true)
            : new ReliableH264FramePacer(30, scenario != Scenario.Fixed30);
        var timings = new ProtocolFrameWriteTimingsWindow();
        var ackQueue = new ConcurrentQueue<(ReliableVideoReceipt Receipt, long Due)>();
        var samples = new List<(double At, double Age)>();
        byte[] payload = RandomNumberGenerator.GetBytes(frameBytes);
        byte[] hash = SHA256.HashData(payload.AsSpan(16));
        long receivedBytes = 0, maxPendingBytes = 0;
        int sent = 0, received = 0, count = 0;
        var changes = new List<object>();
        Task consume = Task.Run(async () => {
            try
            {
                while (true)
                {
                    var message = await Protocol.ReadMessageAsync(receiveStream, receiveSession, token);
                    if (message.Type != (feedbackEnabled ? MessageType.TrackedVideoFrame : MessageType.VideoFrame))
                        throw new IOException("Unexpected fixture frame type");
                    long arrival = Stopwatch.GetTimestamp();
                    long sequence = 0;
                    RemoteFrame frame;
                    if (feedbackEnabled) (sequence, frame) = ReliableVideoFeedbackProtocol.DecodeFrame(message.PayloadMemory);
                    else frame = RemoteMessageCodec.DecodeVideoFrame(message.PayloadMemory);
                    long produced = BinaryPrimitives.ReadInt64LittleEndian(frame.EncodedBuffer.AsSpan(frame.EncodedOffset));
                    if (frame.EncodedLength != frameBytes || !SHA256.HashData(frame.EncodedBuffer.AsSpan(frame.EncodedOffset + 16, frameBytes - 16)).AsSpan().SequenceEqual(hash))
                        throw new IOException("Synthetic image bytes changed");
                    received++;
                    samples.Add((watch.Elapsed.TotalSeconds, Stopwatch.GetElapsedTime(produced, arrival).TotalMilliseconds));
                    if (feedbackEnabled)
                    {
                        receivedBytes += message.PayloadLength + 25;
                        var receipt = new ReliableVideoReceipt(sequence, receivedBytes);
                        if (comparison && receiptDelayMs == 0)
                            await Protocol.WriteMessageAsync(receiveStream, MessageType.ReliableVideoFeedback,
                                ReliableVideoFeedbackProtocol.EncodeReceipt(receipt), receiveSession, ackGate, token);
                        else
                            ackQueue.Enqueue((receipt, VideoFeedbackClock.NowMilliseconds +
                                (comparison ? receiptDelayMs : healthy ? 0 : 300)));
                    }
                }
            }
            catch (EndOfStreamException) { }
        }, token);
        Task sendAcks = Task.Run(async () => {
            if (!feedbackEnabled || (comparison && receiptDelayMs == 0)) return;
            while (!token.IsCancellationRequested)
            {
                ReliableVideoReceipt? latest = null;
                while (ackQueue.TryPeek(out var due) && due.Due <= VideoFeedbackClock.NowMilliseconds)
                    if (ackQueue.TryDequeue(out var item)) latest = item.Receipt;
                if (latest is not null)
                    await Protocol.WriteMessageAsync(receiveStream, MessageType.ReliableVideoFeedback,
                        ReliableVideoFeedbackProtocol.EncodeReceipt(latest), receiveSession, ackGate, token);
                await Task.Delay(comparison ? 1 : 5, token);
            }
        }, token);
        Task readAcks = Task.Run(async () => {
            if (!feedbackEnabled) return;
            while (true)
            {
                var message = await Protocol.ReadMessageAsync(sendStream, sendSession, token);
                if (message.Type != MessageType.ReliableVideoFeedback ||
                    !window.Observe(ReliableVideoFeedbackProtocol.DecodeReceipt(message.PayloadSpan), VideoFeedbackClock.NowMilliseconds))
                    throw new IOException("Invalid receipt in fixture");
            }
        }, token);
        using var sourceTimer = comparison ? new WindowsHighResolutionPacingWaiter() : null;
        int sourceHz = comparison ? SourceHz : 30;
        long origin = Stopwatch.GetTimestamp(), metricsAt = origin, slot = 0, missedSourceSlots = 0;
        int initialTargetFps = pacer.FramesPerSecond;
        void Observe(long now)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(metricsAt, now);
            bool changed = comparison
                ? pacer.Observe(elapsed, count / elapsed.TotalSeconds, timings.AverageSocketWriteMilliseconds,
                    true, window.TakeRelayRateSample(VideoFeedbackClock.NowMilliseconds))
                : pacer.Observe(elapsed, count / elapsed.TotalSeconds, timings.AverageSocketWriteMilliseconds, true);
            if (changed) changes.Add(new { at = watch.Elapsed.TotalSeconds, fps = pacer.FramesPerSecond });
            count = 0; timings.Reset(); metricsAt = now;
        }
        try
        {
            if (comparison) watch.Start();
            while (watch.Elapsed.TotalSeconds < duration)
            {
                // Use absolute source deadlines. If a socket write blocks, take the latest
                // source slot, never a burst of catch-up frames.
                long next = origin + slot * Stopwatch.Frequency / sourceHz;
                long now = Stopwatch.GetTimestamp();
                if (now < next)
                {
                    var wait = Stopwatch.GetElapsedTime(now, next);
                    if (sourceTimer != null) sourceTimer.Wait(wait, token);
                    else await Task.Delay(wait, token);
                    continue;
                }
                long current = Math.Max(slot, (now - origin) * sourceHz / Stopwatch.Frequency);
                if (current >= duration * sourceHz) break;
                missedSourceSlots += current - slot;
                slot = current + 1;
                long produced = origin + current * Stopwatch.Frequency / sourceHz;
                if (comparison && now - metricsAt >= Stopwatch.Frequency) Observe(now);
                if (scenario == Scenario.Fixed30 && current % 2 != 0) continue;
                if (!pacer.TryBeginFrame(now)) continue;
                long sequence = 0;
                if (feedbackEnabled && !window.TryReserve(frameBytes + ReliableVideoFeedbackProtocol.FrameOverhead,
                    VideoFeedbackClock.NowMilliseconds, out sequence, highRateTrial: pacer.FramesPerSecond > 30,
                    retry: pacer.IsRetry)) continue;
                maxPendingBytes = Math.Max(maxPendingBytes, window.PendingBytes);
                BinaryPrimitives.WriteInt64LittleEndian(payload, produced);
                BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), sent);
                timings.Record(feedbackEnabled
                    ? await Protocol.WriteTrackedVideoFrameAsync(sendStream, sequence, 1920, 1080,
                        RemoteFrameFlags.KeyFrame, 0, 0, payload, sendSession, sendGate, token)
                    : await Protocol.WriteVideoFrameMessageAsync(sendStream, 1920, 1080,
                        RemoteFrameEncoding.H264AnnexB, RemoteFrameFlags.KeyFrame, 0, 0, payload, sendSession, sendGate, token));
                pacer.CommitFrame();
                sent++; count++;
                if (!comparison && Stopwatch.GetTimestamp() - metricsAt >= Stopwatch.Frequency)
                    Observe(Stopwatch.GetTimestamp());
            }
            sender.Client.Shutdown(SocketShutdown.Send);
            await forward.WaitAsync(token); await consume.WaitAsync(token);
            if (received != sent) throw new IOException("Lost an admitted frame");
            object Phase(double from, double to)
            {
                var ages = samples.Where(s => s.At >= from && s.At < to).Select(s => s.Age).Order().ToArray();
                return new { from, to, frames = ages.Length, fps = ages.Length / (to - from),
                    payloadBytes = (long)ages.Length * frameBytes,
                    p50Ms = ages.Length == 0 ? 0 : ages[ages.Length / 2],
                    p95Ms = ages.Length == 0 ? 0 : ages[Math.Min(ages.Length - 1, (int)(ages.Length * .95))],
                    maxMs = ages.Length == 0 ? 0 : ages[^1] };
            }
            if (comparison)
            {
                // The final receipt may still be crossing the reverse bridge after EOF.
                for (int i = 0; i < 200 && window.PendingBytes != 0; i++)
                {
                    if (readAcks.IsCompleted) await readAcks;
                    await Task.Delay(5, token);
                }
                if (sent == 0 || window.PendingBytes != 0) throw new IOException("Missing final frame receipt");
                return new
                {
                    initialTargetFps, finalTargetFps = pacer.FramesPerSecond, changes, missedSourceSlots,
                    sent, received, frameBytes, receivedWireBytes = receivedBytes,
                    maxPendingBytes, deniedByWindow = window.DroppedFrames,
                    initial = Phase(0, LimitAt), beforeLimit = Phase(LimitAt - 4, LimitAt),
                    constrained = Phase(LimitAt, RestoreAt), recovered = Phase(RestoreAt, EndAt),
                    final = Phase(EndAt - 6, EndAt)
                };
            }
            return new { feedbackEnabled, sent, received, maxPendingBytes, droppedBeforeSend = window.DroppedFrames,
                initial = Phase(2, healthy ? duration : 8), constrained = healthy ? null : Phase(10, 18),
                recovered = healthy ? null : Phase(22, 30), changes,
                unchangedBytesPerFrame = frameBytes - 16 };
        }
        finally
        {
            deadline.Cancel();
            try { await Task.WhenAll(forward, reverse, consume, sendAcks, readAcks); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }
    }
}
