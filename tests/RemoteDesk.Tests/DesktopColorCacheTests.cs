using Xunit;
using DesktopColorCache = RemoteDesk.FfmpegDesktopH264Capture.DesktopColorCache;

namespace RemoteDesk.Tests;

public sealed class DesktopColorCacheTests
{
    private const string Executable = "test-ffmpeg.exe";
    private static readonly Rectangle Bounds = new(0, 0, 2560, 1440);
    private static readonly Size Output = new(1920, 1080);
    private static readonly WindowsDesktopDuplicationTarget Dda =
        new(0, 1, FfmpegDesktopH264Capture.AmdVendorId, "Display", "Screen", Bounds);
    private static readonly FfmpegDesktopH264CaptureOptions Wgc = new(
        FfmpegDesktopCaptureBackend.WindowsGraphicsCaptureMonitor, Bounds, Output, 60,
        GraphicsCaptureTarget: new(0, 1, FfmpegDesktopH264Capture.NvidiaVendorId, "Encoder", "Screen", Bounds, false),
        DesktopDuplicationTarget: Dda, AllowStaticFrameSilence: true);

    [Fact]
    public async Task FallbackPrefersMeasuredBuildOnlyForMatchingDdaGeometryAndDiscoveryList()
    {
        string[] paths = ["incompatible.exe", Executable, "untried.exe"];
        var probed = new List<string>();
        var cache = new DesktopColorCache((path, _, _, _) =>
        {
            probed.Add(path);
            return Task.FromResult<SdrVideoColorSpace?>(path == Executable ? SdrVideoColorSpace.NativeDesktop : null);
        });
        var dda = Wgc.ForDesktopDuplication();
        await cache.PrepareAsync(Wgc, () => paths, default);
        Assert.Equal([paths[0], Executable], probed);
        Assert.Equal([Executable, paths[0], paths[2]], FfmpegDesktopH264Capture.GetStartupPaths(dda, paths, cache));
        Assert.Same(paths, FfmpegDesktopH264Capture.GetStartupPaths(Wgc, paths, cache));
        Assert.Same(paths, FfmpegDesktopH264Capture.GetStartupPaths(dda with { OutputSize = Bounds.Size }, paths, cache));
        Assert.Same(paths, FfmpegDesktopH264Capture.GetStartupPaths(dda with
            { DesktopDuplicationTarget = Dda with { AdapterIndex = 3 } }, paths, cache));
        string[] remaining = [paths[0], paths[2]];
        Assert.Same(remaining, FfmpegDesktopH264Capture.GetStartupPaths(dda, remaining, cache));
        await cache.PrepareAsync(Wgc, () => paths, default);
        Assert.Equal(2, probed.Count);
    }

    [Fact]
    public async Task PreparationDoesNotWalkTheEntireSearchPathWhenCalibrationFails()
    {
        var probed = new List<string>();
        var cache = new DesktopColorCache((path, _, _, _) =>
        {
            probed.Add(path);
            return Task.FromResult<SdrVideoColorSpace?>(null);
        });
        await cache.PrepareAsync(Wgc, () => ["a", "b", "c"], default);
        Assert.Equal(["a", "b"], probed);
    }

    [Fact]
    public async Task FallbackAndWarmupShareTheDisplayProbeEvenWhenAnotherWaiterCancels()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<SdrVideoColorSpace?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var cache = new DesktopColorCache((_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return result.Task;
        });
        var warmup = cache.PrepareAsync(Wgc, () => [Executable], default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource();
        var abandoned = cache.GetAsync(Executable, Dda, Output, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        var fallback = cache.GetAsync(Executable, Dda, Output, default);
        Assert.False(fallback.IsCompleted);
        result.SetResult(SdrVideoColorSpace.NativeDesktop);
        await warmup;
        Assert.Equal(SdrVideoColorSpace.NativeDesktop, await fallback);
        Assert.Equal(SdrVideoColorSpace.NativeDesktop, await cache.GetAsync(Executable, Dda, Output, default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailableOrFaultedWarmupAllowsRealFallbackToRetry(bool fault)
    {
        int calls = 0;
        var cache = new DesktopColorCache((_, _, _, _) =>
        {
            if (++calls > 1) return Task.FromResult<SdrVideoColorSpace?>(SdrVideoColorSpace.NativeDesktop);
            return fault ? Task.FromException<SdrVideoColorSpace?>(new IOException("probe failed"))
                : Task.FromResult<SdrVideoColorSpace?>(null);
        });
        await cache.PrepareAsync(Wgc, () => [Executable], default);
        Assert.Equal(SdrVideoColorSpace.NativeDesktop, await cache.GetAsync(Executable, Dda, Output, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task IneligibleTargetsAndPrecancelledWarmupSkipEvenExecutableDiscovery()
    {
        int discoveries = 0;
        IReadOnlyList<string> Paths() { discoveries++; return [Executable]; }
        var cache = new DesktopColorCache((_, _, _, _) => Task.FromResult<SdrVideoColorSpace?>(null));
        await cache.PrepareAsync(Wgc.ForDesktopDuplication(), Paths, default);
        await cache.PrepareAsync(Wgc with { DesktopDuplicationTarget = null }, Paths, default);
        await cache.PrepareAsync(Wgc with { TargetBounds = new(20, 0, Bounds.Width, Bounds.Height) }, Paths, default);
        var rotated = Dda with { Rotation = (Vortice.DXGI.ModeRotation)2 };
        await cache.PrepareAsync(Wgc with { DesktopDuplicationTarget = rotated }, Paths, default);
        await cache.PrepareAsync(Wgc, Paths, new CancellationToken(true));
        Assert.Equal(0, discoveries);
    }

    [Fact]
    public async Task MeasurementsMatchOnlyTheSameExecutableAdapterAndGeometry()
    {
        var probes = new List<(string, int, Size, Size)>();
        var cache = new DesktopColorCache((path, adapter, source, output) =>
        {
            probes.Add((path, adapter, source, output));
            return Task.FromResult<SdrVideoColorSpace?>(SdrVideoColorSpace.NativeDesktop);
        });
        await cache.PrepareAsync(Wgc, () => [Executable], default);
        await cache.GetAsync(Executable, Dda, Output, default);
        await cache.GetAsync(Executable, Dda with { AdapterIndex = 2 }, Output, default);
        await cache.GetAsync(Executable, Dda with { Bounds = new(0, 0, 3840, 2160) }, Output, default);
        await cache.GetAsync(Executable, Dda, new(1280, 720), default);
        await cache.GetAsync("other.exe", Dda, Output, default);
        Assert.Equal(new[]
        {
            (Executable, 0, Bounds.Size, Output),
            (Executable, 2, Bounds.Size, Output),
            (Executable, 0, new Size(3840, 2160), Output),
            (Executable, 0, Bounds.Size, new Size(1280, 720)),
            ("other.exe", 0, Bounds.Size, Output)
        }, probes);
    }
}
