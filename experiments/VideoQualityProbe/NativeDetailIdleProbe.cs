using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using RemoteDesk;
using RemoteDesk.NativeDetail;

// Local fixed test window -> isolated capture worker -> real tile cache and receipts.
// Presentation timestamps are simulated. No network, display readback or external input.
internal static class NativeDetailIdleProbe
{
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);

    private sealed class Canvas(Bitmap fixture) : Form
    {
        internal bool Edited;
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Edited) e.Graphics.Clear(Color.Navy);
            else e.Graphics.DrawImageUnscaled(fixture, 0, 0);
        }
    }

    internal static void Run(string fixtures)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var power = WindowsRemoteSessionPowerRequest.TryAcquire(Console.WriteLine);
        Screen monitor = Screen.PrimaryScreen ?? throw new IOException("Missing primary monitor.");
        Rectangle crop = new((monitor.Bounds.Width - 1920) / 2, (monitor.Bounds.Height - 1080) / 2, 1920, 1080);
        if (!new Rectangle(Point.Empty, monitor.Bounds.Size).Contains(crop))
            throw new IOException("Requires a 1080p or larger monitor.");
        if (!WindowsGraphicsCaptureTargetResolver.TryResolveCandidates(monitor.DeviceName, monitor.Bounds,
            out _, out var target, out string failure) || target is null) throw new IOException(failure);
        using var fixture = new Bitmap(Path.Combine(fixtures, "native-reference.png"));
        var location = new Point(monitor.Bounds.Left + crop.X, monitor.Bounds.Top + crop.Y);
        using var canvas = new Canvas(fixture)
        {
            AutoScaleMode = AutoScaleMode.None, FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual, Location = location,
            ClientSize = crop.Size, ShowInTaskbar = false
        };
        canvas.Show();
        canvas.TopMost = true;
        canvas.BringToFront();
        canvas.Refresh();
        Application.DoEvents();
        if (canvas.RectangleToScreen(canvas.ClientRectangle) != new Rectangle(location, crop.Size))
            throw new IOException("Fixture does not cover the crop.");
        // The shell's opening animation can briefly leave the old window as
        // the hit-test target. Start the capture worker only after it settles.
        Point sample = canvas.PointToScreen(new(960, 540));
        long opening = Environment.TickCount64;
        while (WindowFromPoint(sample) != canvas.Handle)
        {
            if (!canvas.Visible || Environment.TickCount64 - opening > 1500)
                throw new IOException("Fixture obscured before capture.");
            Thread.Sleep(10);
            Application.DoEvents();
        }
        var request = new NativeDetailRequest(new(1, 1, crop.Width, crop.Height), new(0, 0, crop.Width, crop.Height), true, true);
        using var cache = new NativeDetailViewerSession();
        cache.BeginRequest(request);
        var input = new RemoteInteractionActivity();
        NativeDetailFeedback? receipt = null;
        long started = Stopwatch.GetTimestamp();
        var worker = new NativeDetailCaptureWorker(new(target, 1, crop.Size, 60, 18_000_000, crop), 0,
            () => request, () => true, () => true, () => Volatile.Read(ref receipt), _ => { }, () => { }, input);
        try
        {
            long start = Environment.TickCount64, completeAt = 0, changedAt = 0, steadyBytes = 0, total = 0;
            int[] counts = new int[3];
            int page = 0, repeats = 0, minCache = 135, versionChanges = 0;
            int center = request.Context.TileCount / 2;
            long previousVersion = 0, lastCapture = 0;
            double longestGapMs = 0, longestFillGapMs = 0;
            while (Environment.TickCount64 - start < 35_000)
            {
                Application.DoEvents();
                if (worker.Completion.IsCompleted || !canvas.Visible || canvas.WindowState != FormWindowState.Normal)
                    throw new IOException(worker.Failure ?? "Fixture stopped.");
                if (WindowFromPoint(sample) != canvas.Handle)
                    throw new IOException("Fixture obscured.");
                while (worker.TryTakeTransfer(out var patch) && patch is not null)
                    for (int offset = 0; offset < patch.Encoded.Length; offset += DetailWire.ChunkBytes)
                        if (!cache.TryQueueChunk(patch.Chunk(offset))) break;
                long now = Environment.TickCount64;
                if (completeAt != 0 && now - completeAt >= 5000 && changedAt == 0)
                {
                    changedAt = now;
                    input.Record();
                    canvas.Edited = true;
                    canvas.Refresh();
                    Console.WriteLine($"Edit painted in {Stopwatch.GetElapsedTime(input.LastActivityAt).TotalMilliseconds:F1} ms.");
                }
                if (worker.TakeLatest() is not { } frame) { Thread.Sleep(1); continue; }
                if (lastCapture == 0)
                    Console.WriteLine($"First base delivered in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms.");
                else
                {
                    double gap = Stopwatch.GetElapsedTime(lastCapture, frame.CapturedAt).TotalMilliseconds;
                    if (completeAt == 0) longestFillGapMs = Math.Max(longestFillGapMs, gap);
                    else longestGapMs = Math.Max(longestGapMs, gap);
                }
                lastCapture = frame.CapturedAt;
                var identity = new NativeDetailFrameIdentity(frame.Manifest, frame.Video.SourceTime100Nanoseconds);
                cache.ObserveNativeBase(identity);
                cache.TryPresent(identity, identity.DecoderSampleTime, new(Stopwatch.GetTimestamp() + Stopwatch.Frequency));
                total += frame.Video.AnnexBBytes.Length;
                var ack = cache.ReadReceipt(request.Context, page);
                if (ack.Sequence != 0)
                {
                    counts[ack.Page] = BitOperations.PopCount(ack.Tiles);
                    Volatile.Write(ref receipt, new(request.Context, frame.Manifest.Sequence, ack.Sequence, total,
                        ack.Tiles) { TilePage = ack.Page });
                    page = ack.Page + 1;
                }
                if (completeAt == 0 && counts.Sum() == request.Context.TileCount)
                {
                    completeAt = now;
                    previousVersion = frame.Manifest[center];
                    Console.WriteLine($"Cached {counts.Sum()} tiles at {now - start} ms. Longest capture gap during fill {longestFillGapMs:F1} ms.");
                }
                if (changedAt == 0 && completeAt > 0)
                {
                    minCache = Math.Min(minCache, counts.Sum());
                    if (frame.Manifest[center] != previousVersion) versionChanges++;
                    previousVersion = frame.Manifest[center];
                }
                if (changedAt != 0 && frame.CapturedAt > input.LastActivityAt && frame.Manifest[center] != previousVersion)
                {
                    double capture = Stopwatch.GetElapsedTime(input.LastActivityAt, frame.CapturedAt).TotalMilliseconds;
                    double delivered = Stopwatch.GetElapsedTime(input.LastActivityAt).TotalMilliseconds;
                    Console.WriteLine($"Minimum cached {minCache}; center changed {versionChanges} times before edit. {worker.Diagnostics}");
                    string coverage = minCache == request.Context.TileCount && versionChanges == 0
                        ? "Full cache" : "Cache invalidated during sample";
                    Console.WriteLine($"{coverage}, 3 s: {repeats} bases, {steadyBytes} H.264 bytes. Longest capture gap after fill {longestGapMs:F1} ms.");
                    Console.WriteLine($"Changed center version captured at {capture:F1} ms, arrived at {delivered:F1} ms.");
                    return;
                }
                if (changedAt > 0 && now - changedAt > 1000)
                    throw new IOException($"No update in one second. Current version {frame.Manifest[center]}, previous {previousVersion}, age {Stopwatch.GetElapsedTime(frame.CapturedAt).TotalMilliseconds:F1} ms, bytes {frame.Video.AnnexBBytes.Length}. {worker.Diagnostics}");
                if (completeAt > 0 && now - completeAt >= 2000 && changedAt == 0)
                { repeats++; steadyBytes += frame.Video.AnnexBBytes.Length; }
            }
            throw new TimeoutException($"Cache {counts.Sum()} tiles. {worker.Diagnostics}");
        }
        finally
        {
            worker.Stop();
            worker.Completion.Wait(TimeSpan.FromSeconds(4));
        }
    }
}
