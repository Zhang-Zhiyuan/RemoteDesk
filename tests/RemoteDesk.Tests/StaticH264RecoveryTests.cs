using System.Diagnostics;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class StaticH264RecoveryTests
{
    private const RemoteDeviceCapabilities DirectViewer = RemoteDeviceCapabilities.ReliableVideoFeedback |
        RemoteDeviceCapabilities.LowLatencyUdpVideo | RemoteDeviceCapabilities.UdpVideoCongestionFeedback;

    private static FfmpegDesktopH264Frame Frame(long stamp) => new(64, 64,
        RemoteFrameFlags.KeyFrame | RemoteFrameFlags.CodecConfig, H264FrameBufferLease.Wrap([1]), stamp);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreditBeforeOrDuringWaitRetriesTheQuietTailOnlyOnce(bool alreadyAvailable)
    {
        using var selection = new CancellationTokenSource();
        using var credit = new CancellationTokenSource();
        using var tail = new StaticH264Tail();
        var last = Frame(1);
        tail.Defer(last, credit.Token);
        var delays = new List<int>();
        async ValueTask<FfmpegDesktopH264Frame?> Read(int delay, CancellationToken token)
        {
            delays.Add(delay);
            if (delay != 0) await Task.Delay(Timeout.Infinite, token);
            else Assert.Equal(selection.Token, token);
            return null;
        }
        if (alreadyAvailable) credit.Cancel();
        var pending = tail.ReadWithCreditAsync(Read, selection.Token).AsTask();
        if (!alreadyAvailable) credit.Cancel();
        var fresh = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(alreadyAvailable ? new[] { 0 } : new[] { 50, 0 }, delays);
        Assert.False(selection.IsCancellationRequested);
        Assert.Same(last, tail.Select(fresh, running: true));
        using (tail.Own(last))
        {
            Assert.True(tail.Retrying);
            tail.Defer(last); // A subsequent control write has no credit wake.
        }
        Assert.Equal(100, tail.WaitMilliseconds);
        Assert.Null(await tail.ReadWithCreditAsync((delay, token) =>
        {
            Assert.Equal(100, delay);
            Assert.False(token.IsCancellationRequested);
            return ValueTask.FromResult<FfmpegDesktopH264Frame?>(null);
        }, selection.Token));
        Assert.Null(tail.Select(null, running: false));
        Assert.True(last.IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SurfaceRacingWithCreditAlwaysSupersedesTheDeferredFrame(bool mailboxReadCancelled)
    {
        using var credit = new CancellationTokenSource();
        using var tail = new StaticH264Tail();
        var last = Frame(1);
        using var next = Frame(2);
        tail.Defer(last, credit.Token);
        int reads = 0;
        ValueTask<FfmpegDesktopH264Frame?> Read(int delay, CancellationToken token)
        {
            reads++;
            if (delay != 0)
            {
                credit.Cancel();
                if (mailboxReadCancelled) token.ThrowIfCancellationRequested();
            }
            return ValueTask.FromResult<FfmpegDesktopH264Frame?>(next);
        }
        var fresh = await tail.ReadWithCreditAsync(Read, CancellationToken.None);
        Assert.Same(next, tail.Select(fresh, running: true));
        Assert.Equal(mailboxReadCancelled ? 2 : 1, reads);
        Assert.True(last.IsDisposed);
        Assert.False(next.IsDisposed);
        Assert.False(tail.Retrying);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectionCancellationWinsOverCreditAndReleasesAnyRacingSurface(bool frameArrived)
    {
        using var selection = new CancellationTokenSource();
        using var credit = new CancellationTokenSource();
        using var tail = new StaticH264Tail();
        var last = Frame(1);
        var next = frameArrived ? Frame(2) : null;
        tail.Defer(last, credit.Token);
        ValueTask<FfmpegDesktopH264Frame?> Read(int delay, CancellationToken token)
        {
            Assert.NotEqual(0, delay);
            credit.Cancel();
            selection.Cancel();
            if (next is null) token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(next);
        }
        var result = await RemoteHostServer.ReadH264FrameUntilSelectionChangesAsync<FfmpegDesktopH264Frame>(
            ct => tail.ReadWithCreditAsync(Read, ct), selection.Token, CancellationToken.None);
        Assert.True(result.SelectionChanged);
        Assert.Null(result.Frame);
        if (next is not null) Assert.True(next.IsDisposed);
        tail.DisposePending();
        Assert.True(last.IsDisposed);
    }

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
