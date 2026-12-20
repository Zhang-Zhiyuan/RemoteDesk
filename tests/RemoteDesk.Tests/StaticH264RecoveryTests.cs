using System.Diagnostics;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class StaticH264RecoveryTests
{
    private const RemoteDeviceCapabilities DirectViewer = RemoteDeviceCapabilities.ReliableVideoFeedback |
        RemoteDeviceCapabilities.LowLatencyUdpVideo | RemoteDeviceCapabilities.UdpVideoCongestionFeedback;

    [Fact]
    public void StaticTailUsesCurrentVideoRouteInsteadOfAdvertisedUdpSupport()
    {
        const FfmpegDesktopCaptureBackend wgc = FfmpegDesktopCaptureBackend.WindowsGraphicsCaptureMonitor;
        Assert.True(StaticH264Tail.CanDefer(wgc, 1, DirectViewer, udpVideoActive: false));
        Assert.False(StaticH264Tail.CanDefer(wgc, 1, DirectViewer, udpVideoActive: true));
        Assert.False(StaticH264Tail.CanDefer(wgc, 2, DirectViewer, udpVideoActive: false));
        Assert.False(StaticH264Tail.CanDefer(wgc, 1, RemoteDeviceCapabilities.LowLatencyUdpVideo, false));
        Assert.False(StaticH264Tail.CanDefer(FfmpegDesktopCaptureBackend.DesktopDuplicationOutput0,
            1, DirectViewer, udpVideoActive: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectTcpFallbackCanRecoverTheLastSkippedChangeUnlessUdpResumes(bool udpResumed)
    {
        long first = Stopwatch.Frequency;
        long last = first + Stopwatch.Frequency / 60;
        int source = InteractiveH264FrameController.CalculateSourceFramesPerSecond(
            30, true, DirectViewer, supportsGpuSurfaceCapture: true);
        Assert.Equal(60, source);
        var controller = new InteractiveH264FrameController(30, source);
        using var tail = new StaticH264Tail();
        Assert.True(tail.ShouldTransmitIndependent(controller, first, 0, false));
        var final = new FfmpegDesktopH264Frame(1920, 1080,
            RemoteFrameFlags.KeyFrame | RemoteFrameFlags.CodecConfig, H264FrameBufferLease.Wrap([1]), last);
        using (tail.Own(final))
        {
            Assert.False(tail.ShouldTransmitIndependent(controller, last, 0, false));
            tail.Defer(final);
        }
        Assert.False(final.IsDisposed);
        Assert.Same(final, tail.Select(null, running: true));
        using (tail.Own(final))
        {
            Assert.False(controller.ShouldTransmitFrame(last, 0, udpRouteActive: false));
            Assert.Equal(!udpResumed, tail.ShouldTransmitIndependent(controller, last, 0, udpResumed));
        }
        Assert.True(final.IsDisposed);
        Assert.Equal(Timeout.Infinite, tail.WaitMilliseconds);
    }

    [Fact]
    public void RelayViewerCanIdleOnlyOnChangeDrivenCapture()
    {
        const RemoteDeviceCapabilities tcp = RemoteDeviceCapabilities.ReliableVideoFeedback;
        Assert.True(RemoteHostServer.ShouldAllowStaticWgcFrameSilence(
            FfmpegDesktopCaptureBackend.WindowsGraphicsCaptureMonitor, tcp));
        Assert.False(RemoteHostServer.ShouldAllowStaticWgcFrameSilence(
            FfmpegDesktopCaptureBackend.DesktopDuplicationOutput0, tcp));
    }

    [Fact]
    public void NoRefreshWhileIdleButActionsWithoutAnUpdatedFrameRecoverEvenDuringABurst()
    {
        var monitor = new RemoteHostServer.StaticScreenRecovery();
        long second = Stopwatch.Frequency;
        Assert.False(monitor.NeedsRefresh(0, second, 10 * second));
        Assert.False(monitor.NeedsRefresh(second, 0, 300 * second));
        Assert.False(monitor.NeedsRefresh(second, 300 * second, 301 * second));
        Assert.True(monitor.NeedsRefresh(second, 302 * second, 302 * second));
        Assert.False(monitor.NeedsRefresh(303 * second, 302 * second, 310 * second));
        Assert.False(monitor.NeedsRefresh(303 * second, 310 * second, 311 * second));
    }

    [Theory]
    [InlineData(1, 0, 749, false)]
    [InlineData(1, 0, 750, true)]
    [InlineData(1, 0, 30000, true)]
    [InlineData(1, 1, 30000, false)]
    [InlineData(0, 0, 30000, false)]
    [InlineData(2, 1, 0, false)]
    public void OnlyUnservedRequestsOnSilentCaptureCauseRecovery(int request, int delivered, int silenceMs, bool expected)
    {
        long start = Stopwatch.Frequency;
        Assert.Equal(expected, RemoteHostServer.ShouldRecoverStaticH264KeyFrame(request, delivered,
            start, start + Stopwatch.Frequency * silenceMs / 1000));
    }

    [Fact]
    public void StartupWithoutFrameAndInvalidTimeNeverCountAsStaticRecovery()
    {
        Assert.False(RemoteHostServer.ShouldRecoverStaticH264KeyFrame(1, 0, 0, Stopwatch.Frequency * 20));
        Assert.False(RemoteHostServer.ShouldRecoverStaticH264KeyFrame(1, 0, 100, 99));
    }

    [Fact]
    public async Task StaticRecoveryUnblocksFrameReadWithoutCancellingTheSession()
    {
        using var session = new CancellationTokenSource();
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        async ValueTask<object?> Read(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }
        var pending = RemoteHostServer.ReadH264FrameUntilSelectionChangesAsync<object>(Read, capture.Token, session.Token).AsTask();
        var messages = new List<string>();
        await RemoteHostServer.MonitorStaticH264CaptureTargetAsync(() => false, () => true, capture.Cancel,
            messages.Add, capture.Token, (_, _) => Task.CompletedTask, () => true);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(result.SelectionChanged);
        Assert.Null(result.Frame);
        Assert.False(session.IsCancellationRequested);
        Assert.Contains("恢复帧请求", Assert.Single(messages));
    }

    [Fact]
    public async Task SilentCaptureRechecksInputDesktopWithoutAFrameOrViewerRequest()
    {
        using var session = new CancellationTokenSource();
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        async ValueTask<object?> SilentRead(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }
        var pending = RemoteHostServer.ReadH264FrameUntilSelectionChangesAsync<object>(SilentRead, capture.Token, session.Token).AsTask();
        int checks = 0;
        var logs = new List<string>();
        await RemoteHostServer.MonitorStaticH264CaptureTargetAsync(() => false, () => true,
            capture.Cancel, logs.Add, capture.Token, (_, _) => Task.CompletedTask,
            needsKeyFrameRecovery: () => false, desktopChangedWhileSilent: () => ++checks == 3);
        Assert.True((await pending.WaitAsync(TimeSpan.FromSeconds(1))).SelectionChanged);
        Assert.False(session.IsCancellationRequested);
        Assert.Contains("交互桌面已切换", Assert.Single(logs));
    }

    [Fact]
    public async Task ObsoleteTargetNeverStartsRecoveryForAnotherScreen()
    {
        await RemoteHostServer.MonitorStaticH264CaptureTargetAsync(() => false, () => false,
            () => Assert.Fail("Stale target cancelled capture"), _ => { }, CancellationToken.None,
            (_, _) => Task.CompletedTask, () => throw new InvalidOperationException("Must not inspect old capture"));
    }
}
