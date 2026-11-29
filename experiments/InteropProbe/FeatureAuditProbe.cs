using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RemoteDesk;

// Actual product client against an explicitly owned Linux/Xvfb host. Never
// touch the local clipboard or install/update anything. Input is opt-in and
// restricted by the caller to the owned 1920x1080 interop target.
internal static class FeatureAuditProbe
{
    internal static async Task<int> RunAsync(JsonElement config, string output)
    {
        var checks = new List<object>();
        string? failure = null;
        bool relayAudit = Program.RelayOptions(config) is not null;
        // Allow the owned host to start hardware encoding on a slow WAN.
        // This expands only the bounded harness, never product reply deadlines.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(relayAudit ? 8 : 4));
        var token = deadline.Token;
        string incoming = Path.Combine(output, "incoming");
        Directory.CreateDirectory(incoming);
        int isolatedClipboardCalls = 0;
        using var client = new RemoteViewerClient(() => incoming, _ => {
            Interlocked.Increment(ref isolatedClipboardCalls);
            return Task.CompletedTask;
        });
        var returnedBytes = Encoding.UTF8.GetBytes("RemoteDesk owned return fixture 中文😀\n");
        client.ConfirmRemoteClipboardFileTransfer = (items, _) => items.Count == 1 &&
            items[0].TransferName == "return-fixture.txt" && items[0].SizeBytes == returnedBytes.Length;
        using var log = new StreamWriter(Path.Combine(output, "client.log")) { AutoFlush = true };
        object logLock = new();
        client.Log += text => { lock (logLock) log.WriteLine($"{DateTimeOffset.Now:O} {text}"); };
        client.ClipboardStatusReceived += text => { lock (logLock) log.WriteLine($"{DateTimeOffset.Now:O} CLIPBOARD: {text}"); };
        client.FileTransferStatusReceived += (ok, text) => { lock (logLock) log.WriteLine($"FILE {ok}: {text}"); };
        int frames = 0, jpeg = 0, h264 = 0, targetChanges = 0;
        bool measureClick = config.TryGetProperty("measureClick", out var measure) && measure.GetBoolean();
        var clock = Stopwatch.StartNew();
        var arrivals = new List<double>();
        using var trace = measureClick ? File.Create(Path.Combine(output, "click.h264")) : null;
        bool recording = false;
        double clickTime = 0;
        CaptureTargetInfo[] targets = [];
        RemoteDeviceDescriptor? descriptor = null;
        client.FrameReceived += frame => {
            Interlocked.Increment(ref frames);
            if (frame.Encoding == RemoteFrameEncoding.H264AnnexB)
            {
                Interlocked.Increment(ref h264);
                if (trace != null)
                {
                    lock (arrivals)
                    {
                        if (recording && trace.Length + frame.EncodedLength <= 32 * 1024 * 1024)
                        {
                            arrivals.Add(clock.Elapsed.TotalMilliseconds);
                            trace.Write(frame.EncodedBuffer, frame.EncodedOffset, frame.EncodedLength);
                        }
                    }
                }
            }
            else Interlocked.Increment(ref jpeg);
        };
        client.DeviceInfoReceived += info => descriptor = info;
        client.CaptureTargetsReceived += value => targets = value.ToArray();
        client.CaptureTargetChanged += _ => Interlocked.Increment(ref targetChanges);
        void Check(string name, bool passed, object? details = null)
        {
            checks.Add(new { name, passed, details });
            Program.Save(Path.Combine(output, "features.json"), new { complete = false, checks });
            Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
            if (!passed) throw new InvalidOperationException(name);
        }
        async Task Until(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition() && watch.Elapsed.TotalSeconds < (relayAudit ? 75 : 35)) await Task.Delay(100, token);
            if (!condition()) throw new TimeoutException("Expected peer state did not arrive");
        }
        RelayConnectionOptions? relay = Program.RelayOptions(config);
        Task Connect(RemoteViewerClient target, string password) => relay is null
            ? target.ConnectAsync(config.GetProperty("host").GetString()!, config.GetProperty("port").GetInt32(),
                password, ViewerVideoMode.Automatic, token)
            : target.ConnectViaRelayAsync(relay, password, ViewerVideoMode.Automatic, token);
        string password = config.GetProperty("password").GetString()!;
        try
        {
            bool rejected = false;
            try { await Connect(client, password + "-invalid"); }
            catch (UnauthorizedAccessException) { rejected = true; }
            Check("Wrong password rejected without opening a session", rejected && !client.IsConnected);
            await Connect(client, password);
            await Until(() => descriptor != null && h264 >= 5 && targets.Length > 0);
            Check("Linux capability negotiation and continuous H.264 frames", descriptor!.Platform == "Linux",
                new { capabilities = descriptor.Capabilities.ToString(), frames, h264, targets });
            int before = targetChanges, beforeFrames = frames;
            await client.SelectCaptureTargetAsync(targets[0].Id);
            await Until(() => targetChanges > before && frames > beforeFrames + 3);
            Check("Capture target selection acknowledged and video continues", true);
            if (config.TryGetProperty("ownedInputFixture", out var inputFixture) && inputFixture.GetBoolean())
            {
                if (config.TryGetProperty("idleSeconds", out var wait) && wait.GetInt32() > 0)
                {
                    var idle = Stopwatch.StartNew();
                    var generation = client.InputConnectionGeneration;
                    await Task.Delay(TimeSpan.FromSeconds(wait.GetInt32()), token);
                    Check("Static desktop kept the same session while idle", client.IsConnected &&
                        generation == client.InputConnectionGeneration, new { seconds = idle.Elapsed.TotalSeconds });
                }
                async Task Click(int x, int y)
                {
                    await client.SendInputAsync(RemoteInputCommand.MouseMove(x, y));
                    await client.SendInputAsync(RemoteInputCommand.MouseDown(RemoteMouseButton.Left, x, y));
                    if (measureClick && x == 350 && y == 400)
                        clickTime = clock.Elapsed.TotalMilliseconds;
                    await client.SendInputAsync(RemoteInputCommand.MouseUp(RemoteMouseButton.Left, x, y));
                    await Task.Delay(500, token);
                }
                if (measureClick)
                {
                    lock (arrivals) recording = true;
                    await Until(() => { lock (arrivals) return arrivals.Count > 0; });
                }
                await Click(350, 400);
                if (measureClick)
                {
                    await Task.Delay(8000, token);
                    lock (arrivals) recording = false;
                    Program.Save(Path.Combine(output, "click-times.json"), new { clickTime, arrivals });
                }
                await Click(350, 620);
                await client.SendInputAsync(RemoteInputCommand.KeyDown(0xa2));
                await client.SendInputAsync(RemoteInputCommand.KeyDown(0x41));
                await client.SendInputAsync(RemoteInputCommand.KeyUp(0x41));
                await client.SendInputAsync(RemoteInputCommand.KeyUp(0xa2));
                await client.SendInputAsync(RemoteInputCommand.KeyDown(0x08));
                await client.SendInputAsync(RemoteInputCommand.KeyUp(0x08));
                await client.SendInputAsync(RemoteInputCommand.KeyDown(0xa1));
                await client.SendInputAsync(RemoteInputCommand.KeyDown(0x41));
                await client.SendInputAsync(RemoteInputCommand.KeyUp(0x41));
                await client.SendInputAsync(RemoteInputCommand.KeyUp(0xa1));
                var sent = client.SendTextInput(" RemoteDesk 中文😀");
                Check("Owned target click, right Shift and Unicode queued; caller must verify remote state",
                    sent.SentCodePoints == 15 && !sent.Truncated);
            }
            Check("Send known Chinese/emoji clipboard text to owned Xvfb only",
                await client.SendClipboardTextToRemoteAsync("RemoteDesk clipboard 中文😀"));
            var bytes = Enumerable.Range(0, 128 * 1024 + 31).Select(i => (byte)(i % 239)).ToArray();
            var upload = Path.Combine(output, "upload-中文.bin");
            await File.WriteAllBytesAsync(upload, bytes, token);
            await client.SendFileToRemoteAsync(upload).WaitAsync(token);
            await client.SendFileToRemoteAsync(upload).WaitAsync(token);
            var empty = Path.Combine(output, "empty.txt");
            await File.WriteAllBytesAsync(empty, [], token);
            await client.SendFileToRemoteAsync(empty).WaitAsync(token);
            var directory = Path.Combine(output, "directory-fixture");
            Directory.CreateDirectory(Path.Combine(directory, "nested"));
            string archivedSource = Path.Combine(directory, "nested", "中文.txt");
            await File.WriteAllTextAsync(archivedSource, "nested 中文😀", new UTF8Encoding(false), token);
            File.SetLastWriteTimeUtc(archivedSource, DateTime.UnixEpoch);
            await client.SendFileToRemoteAsync(directory).WaitAsync(token);
            Check("Pre-1980 directory file transfers without changing the source timestamp",
                File.GetLastWriteTimeUtc(archivedSource) == DateTime.UnixEpoch);
            Check("Files, duplicate name, empty file and directory sent (remote hashes checked separately)", true,
                new { bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
            var returned = await client.RequestRemoteClipboardFilesForDragOutAsync(token);
            Check("Gesture-confirmed returned file verified using isolated clipboard callback",
                returned.Success && returned.LocalPaths.Count == 1 && isolatedClipboardCalls == 1 &&
                (await File.ReadAllBytesAsync(returned.LocalPaths[0], token)).AsSpan().SequenceEqual(returnedBytes),
                new { returned.Outcome, isolatedClipboardCalls, actualWindowsClipboardTouched = false });
            int beforeRecovery = h264;
            await client.RequestVideoKeyFrameAsync();
            await Until(() => h264 >= beforeRecovery + 5);
            Check("H.264 continues after a keyframe request", true, new { h264 });
            using (var replacement = new RemoteViewerClient(() => incoming, _ => Task.CompletedTask))
            {
                int replacementFrames = 0;
                replacement.FrameReceived += _ => Interlocked.Increment(ref replacementFrames);
                await Connect(replacement, password);
                await Until(() => !client.IsConnected && replacementFrames >= 5);
                Check("New viewer replaces old viewer and receives frames", true);
                await replacement.DisconnectAsync();
            }
            await client.DisconnectAsync();
            for (int i = 0; i < 2; i++)
            {
                int receivedBefore = frames;
                await Connect(client, password);
                await Until(() => frames >= receivedBefore + 5);
                await client.DisconnectAsync();
            }
            Check("Same client reconnects twice with fresh frames", true);
        }
        catch (Exception error) { failure = error.GetType().Name + ": " + error.Message; }
        finally
        {
            await client.DisconnectAsync();
            Program.Save(Path.Combine(output, "features.json"), new {
                complete = failure == null, failure, checks, frames, jpeg, h264,
                scope = "Actual Windows product client to owned Linux Xvfb; physical/WSL environment is recorded by the caller; no Windows capture/input or local clipboard mutation",
                route = relay is null ? "direct LAN" : "native public relay TLS/TCP; no LAN fallback"
            });
        }
        return failure == null ? 0 : 1;
    }
}
