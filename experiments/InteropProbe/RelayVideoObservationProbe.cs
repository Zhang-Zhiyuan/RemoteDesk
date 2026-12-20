using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RemoteDesk;

// Bounded authenticated transport observation. No GUI, input, clipboard,
// file transfer, screenshot export, video-mode renegotiation or takeover.
internal static class RelayVideoObservationProbe
{
    // One slot per completed interval, including headroom over 155 s at 120 Hz.
    // Never retain frame data or grow storage in response to a fast sender.
    private sealed class FrameIntervals
    {
        private readonly long[] gaps = new long[20_480];
        private long first = -1, last = -1, count, max, maxStart, over100, over250;

        public void Record(long now)
        {
            if (first < 0) first = now;
            else
            {
                long gap = now - last;
                if (count < gaps.Length) gaps[count] = gap;
                if (count == 0 || gap > max) { max = gap; maxStart = last; }
                if (gap > Stopwatch.Frequency / 10) over100++;
                if (gap > Stopwatch.Frequency / 4) over250++;
                count++;
            }
            last = now;
        }

        public object Summary(long end)
        {
            static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;
            bool complete = count <= gaps.Length;
            if (complete) Array.Sort(gaps, 0, (int)count);
            double? Percentile(double p) => count == 0 || !complete ? null :
                Seconds(gaps[(int)Math.Ceiling(p * count) - 1]) * 1000;

            // Only completed arrival gaps contribute. Quiet time after the last
            // frame can reflect a static desktop, so report it separately.
            return new
            {
                observedSeconds = Seconds(end), intervalCount = count,
                firstFrameSeconds = first < 0 ? (double?)null : Seconds(first),
                lastFrameSeconds = last < 0 ? (double?)null : Seconds(last),
                tailSilenceMs = last < 0 ? (double?)null : Seconds(end - last) * 1000,
                averageFps = last <= first ? (double?)null : count / Seconds(last - first),
                percentilesTruncated = !complete,
                p50Ms = Percentile(.50), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
                maxMs = count == 0 ? (double?)null : Seconds(max) * 1000,
                maxGapStartSeconds = count == 0 ? (double?)null : Seconds(maxStart),
                maxGapEndSeconds = count == 0 ? (double?)null : Seconds(maxStart + max),
                gapsOver100Ms = over100, gapsOver250Ms = over250
            };
        }
    }

    internal static async Task<int> RunAsync(JsonElement config, string output)
    {
        var settings = new AppSettingsService().Load();
        var saved = settings.Relay;
        if (string.IsNullOrWhiteSpace(saved.ServerAddress) ||
            saved.ServerAddress != config.GetProperty("expectedServer").GetString() || string.IsNullOrEmpty(saved.SshHostKeySha256))
            throw new InvalidOperationException("Unexpected relay identity");
        string id = Guid.Parse(config.GetProperty("deviceId").GetString()!).ToString("D");
        RemoteDeviceIdentity.LocalId = saved.DeviceId;
        bool local = RemoteDeviceIdentity.Same(id, RemoteDeviceIdentity.LocalId);
        var options = new RelayConnectionOptions(saved.ServerAddress, saved.RelayPort,
            AppSettingsService.UnprotectSecret(saved.ProtectedAccessToken), saved.TlsCertificateSha256!, id).Validate();
        int seconds = config.TryGetProperty("seconds", out var duration) ? duration.GetInt32() : 35;
        if (seconds is < 10 or > 120) throw new ArgumentOutOfRangeException(nameof(seconds));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 35));
        var device = (await RelayTunnelClient.ListDevicesAsync(options, deadline.Token)).Single(x => x.DeviceId == id);
        if (device.Busy) throw new InvalidOperationException("Device is in use; no takeover");
        string? key = config.TryGetProperty("deviceKey", out var explicitKey)
            ? explicitKey.GetString()
            : RelayWindowsUpdateProbe.Credentials(settings, options, device).FirstOrDefault().Secret;
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("No saved or explicitly supplied device key.");
        using var client = new RemoteViewerClient(allowLocalConnectionsForTesting: local);
        var identity = new TaskCompletionSource<RemoteDeviceDescriptor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnostics = new ConcurrentQueue<object>();
        var logs = new ConcurrentQueue<string>();
        var firstFrames = new List<object>(6);
        var intervals = new FrameIntervals();
        bool finished = false;
        client.Log += value => { logs.Enqueue(value); while (logs.Count > 30) logs.TryDequeue(out _); };
        var samples = new List<object>();
        var clock = Stopwatch.StartNew();
        long frames = 0, h264 = 0, jpeg = 0, bytes = 0, rttMicroseconds = 0;
        long identicalH264Frames = 0;
        byte[]? previousH264Hash = null;
        object Finish()
        {
            lock (intervals)
            {
                finished = true;
                return intervals.Summary(clock.ElapsedTicks);
            }
        }
        client.DeviceInfoReceived += value => { if (value.DeviceId is not null) identity.TrySetResult(value); };
        client.FrameReceived += frame =>
        {
            lock (intervals)
            {
                if (finished) return;
                long now = clock.ElapsedTicks; // Before hashing or recording frame metadata.
                intervals.Record(now);
                frames++;
                if (frame.Encoding == RemoteFrameEncoding.H264AnnexB)
                {
                    h264++;
                    byte[] hash = SHA256.HashData(frame.EncodedBuffer.AsSpan(frame.EncodedOffset, frame.EncodedLength));
                    if (previousH264Hash?.AsSpan().SequenceEqual(hash) == true) identicalH264Frames++;
                    previousH264Hash = hash;
                }
                else jpeg++;
                bytes += frame.EncodedLength;
                if (firstFrames.Count < 6) firstFrames.Add(new { atSeconds = now / (double)Stopwatch.Frequency,
                    encoding = frame.Encoding.ToString(), frame.Width, frame.Height, frame.EncodedLength });
            }
        };
        client.RoundTripUpdated += value => Interlocked.Exchange(ref rttMicroseconds, (long)(value.TotalMilliseconds * 1000));
        client.HostVideoDiagnosticsReceived += value =>
        {
            diagnostics.Enqueue(new { atSeconds = clock.Elapsed.TotalSeconds, message = value });
            while (diagnostics.Count > 30) diagnostics.TryDequeue(out _);
        };
        try
        {
            await client.ConnectViaRelayAsync(options, key, ViewerVideoMode.Automatic, deadline.Token);
            var info = await identity.Task.WaitAsync(deadline.Token);
            if (!RemoteDeviceIdentity.Same(info.DeviceId, id)) throw new InvalidOperationException("Authenticated device identity mismatch");
            long previousFrames = 0, previousBytes = 0;
            for (int i = 0; i < seconds / 5; i++)
            {
                await Task.Delay(5000, deadline.Token);
                if (!client.IsConnected) throw new IOException("Observation disconnected");
                long count, size, h264Frames, jpegFrames;
                double atSeconds;
                lock (intervals)
                {
                    atSeconds = clock.Elapsed.TotalSeconds;
                    count = frames; size = bytes; h264Frames = h264; jpegFrames = jpeg;
                }
                var sample = new { atSeconds, receivedFps = (count - previousFrames) / 5d,
                    receivedMbps = (size - previousBytes) * 8d / 5_000_000,
                    heartbeatIncludingQueuesMs = Interlocked.Read(ref rttMicroseconds) / 1000d,
                    h264Frames, jpegFrames };
                samples.Add(sample);
                Console.WriteLine(JsonSerializer.Serialize(sample));
                previousFrames = count; previousBytes = size;
                await client.RequestHostVideoDiagnosticsAsync();
            }
            await Task.Delay(1500, deadline.Token);
            var frameIntervals = Finish();
            Program.Save(Path.Combine(output, "observation.json"), new { deviceId = id, info.BuildStamp,
                scope = "Authenticated public-relay video receipt and host diagnostics; no hardware rendering or user-input latency measurement",
                frames, h264, jpeg, identicalH264Frames, samples, frameIntervals, firstFrames, logs = logs.ToArray(),
                diagnostics = diagnostics.ToArray(), connectedAtEnd = client.IsConnected });
            return frames > 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            var frameIntervals = Finish();
            Program.Save(Path.Combine(output, "failure.json"), new { deviceId = id,
                error = error.GetType().Name, message = error.Message, frames, h264, jpeg, samples,
                frameIntervals, firstFrames, logs = logs.ToArray(), diagnostics = diagnostics.ToArray() });
            throw;
        }
        finally { await client.DisconnectAsync(); }
    }
}
