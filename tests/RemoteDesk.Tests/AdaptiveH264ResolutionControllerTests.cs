using System.Drawing;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class AdaptiveH264ResolutionControllerTests
{
    [Theory]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(2160, 3840, 1080, 1920)]
    public void ReliableAdaptiveStartupAvoidsLargeBurstButCanRecover(int width, int height, int outWidth, int outHeight)
    {
        var requested = new Size(width, height);
        var controller = new AdaptiveH264ResolutionController(requested, 30, true, startReduced: true);
        Assert.Equal(new Size(outWidth, outHeight), controller.OutputSize);
        Assert.Equal(requested, controller.RequestedSize);
        for (int i = 0; i < 44; i++) Assert.False(Observe(controller, fps: 30, writeMs: .1));
        Assert.True(Observe(controller, fps: 30, writeMs: .1));
        Assert.Equal(requested, controller.OutputSize);
        Assert.Equal(requested, new AdaptiveH264ResolutionController(requested, 30, false, startReduced: true).OutputSize);
    }

    [Fact]
    public void TcpWarmupOfAnUdpCapableSessionCannotLowerItsSpatialQuality()
    {
        Assert.False(RemoteHostServer.ShouldAdaptReliableH264Resolution(true,
            RemoteDeviceCapabilities.LowLatencyUdpVideo));
        Assert.False(RemoteHostServer.ShouldAdaptReliableH264Resolution(false, RemoteDeviceCapabilities.None));
        Assert.True(RemoteHostServer.ShouldAdaptReliableH264Resolution(true,
            RemoteViewerClient.RelayTransportViewerCapabilities));
    }

    private static AdaptiveH264ResolutionController Create(bool enabled = true) =>
        new(new Size(3840, 2160), 30, enabled);

    [Fact]
    public void FastFirstHopCannotHideSustainedReceiverDropsAfterOrdinaryPromotion()
    {
        var c = new AdaptiveH264ResolutionController(new Size(3840, 2160), 30, true, startReduced: true);
        for (int i = 0; i < 45; i++) Observe(c, fps: 30, writeMs: .1);
        Assert.False(c.IsReduced);

        // Representative one-second samples after a 1080p -> 4K relay trial.
        bool Sample(double fps, double writeMs, int skipped) =>
            c.Observe(TimeSpan.FromSeconds(1), fps, writeMs, 24, true, rejectedByReceiverWindow: skipped);
        Assert.False(Sample(14.8, 9.73, 22));
        Assert.False(Sample(12.8, 9.74, 14));
        Assert.True(Sample(10.8, .14, 18));
        Assert.True(c.IsReduced);
        for (int i = 0; i < 120; i++) Assert.False(Sample(30, .1, 0));
    }

    [Fact]
    public void OrdinaryNativeTrialBacksOutOfPersistentModerateReceiverBacklog()
    {
        var c = new AdaptiveH264ResolutionController(new Size(3840, 2160), 30, true, startReduced: true);
        for (int i = 0; i < 45; i++) Observe(c, fps: 30, writeMs: .1);
        Assert.False(c.IsReduced);

        // 45 Mbps simulated relay. Fewer than half the source frames are
        // rejected, but the outstanding frames repeatedly exceed their budget.
        bool Sample(double fps, int skipped, bool aged) =>
            c.Observe(TimeSpan.FromSeconds(1), fps, .1, 39, true, receiverQueueDelayed: aged,
                rejectedByReceiverWindow: skipped, receiver: new RelayRateSample(20, skipped, 125, 91, true));
        Assert.False(Sample(21, 9, true));
        Assert.False(Sample(19, 11, true));
        Assert.False(Sample(21, 9, false));
        Assert.False(Sample(21, 9, true));
        Assert.False(Sample(19, 11, true));
        Assert.True(Sample(21, 9, true));
        Assert.True(c.IsReduced);
    }

    [Theory]
    [InlineData(30, 0, false)]
    [InlineData(20, 10, false)]
    [InlineData(20, 1, true)]
    [InlineData(9, 5, true)]
    [InlineData(2, 0, true)]
    [InlineData(25, 5, true)]
    public void OrdinaryNativeTrialIgnoresLongRttOrInsufficientSourceActivity(double fps, int skipped, bool aged)
    {
        var c = new AdaptiveH264ResolutionController(new Size(3840, 2160), 30, true, startReduced: true);
        for (int i = 0; i < 45; i++) Observe(c, fps: 30, writeMs: .1);
        Assert.False(c.IsReduced);
        for (int i = 0; i < 15; i++)
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), fps, .1, 30, true, receiverQueueDelayed: aged,
                rejectedByReceiverWindow: skipped, receiver: new RelayRateSample(19, skipped, 230, aged ? 65 : 0, true)));
        Assert.False(c.IsReduced);
    }

    [Fact]
    public void ReceiverPressureMustBeSustainedAndSpecificToActiveReliableVideo()
    {
        var c = Create();
        for (int i = 0; i < 15; i++)
        {
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 9, .2, 16, true, rejectedByReceiverWindow: 17));
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 9, .2, 16, true, rejectedByReceiverWindow: 18));
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 9, .2, 16, true, rejectedByReceiverWindow: 1));
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 9, .2, 16, false, rejectedByReceiverWindow: 20));
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 24, .2, 16, true, rejectedByReceiverWindow: 6));
            Assert.False(c.Observe(TimeSpan.FromSeconds(12), 2, .2, 16, true, rejectedByReceiverWindow: 200));
        }
        Assert.False(c.IsReduced);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void FastPartialReceiptsCannotPromoteWhileReceiverWindowIsBackedUp(bool delayed, int rejected)
    {
        var c = new AdaptiveH264ResolutionController(new Size(3840, 2160), 30, true, startReduced: true);
        for (int i = 0; i < 60; i++)
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 30, .1, 12, true, 200_000_000, delayed, rejected));
        Assert.True(c.IsReduced);
        for (int i = 0; i < 7; i++)
            Assert.False(c.Observe(TimeSpan.FromSeconds(1), 30, .1, 12, true, 200_000_000));
        Assert.True(c.Observe(TimeSpan.FromSeconds(1), 30, .1, 12, true, 200_000_000));
    }

    [Fact]
    public void SustainedEndToEndHeadroomCanRecoverAtReadingCadenceAndRetryOnceAfterARealLinkChange()
    {
        var c = new AdaptiveH264ResolutionController(new Size(3840, 2160), 30, true, startReduced: true);
        bool Sample(double bps = 200_000_000) => c.Observe(TimeSpan.FromSeconds(1), 11, .1, 8, true, bps);
        for (int i = 0; i < 7; i++) Assert.False(Sample());
        Assert.False(Sample(0)); // Lose continuity.
        for (int i = 0; i < 7; i++) Assert.False(Sample());
        Assert.True(Sample());
        // Fast writes to a relay can conceal a congested last hop after promotion.
        bool SlowReceiver() => c.Observe(TimeSpan.FromSeconds(1), 11, .1, 8, true, receiverQueueDelayed: true);
        Assert.False(SlowReceiver());
        Assert.False(SlowReceiver());
        Assert.True(SlowReceiver());
        Assert.True(c.IsReduced);
        for (int i = 0; i < 44; i++) Assert.False(Sample());
        Assert.True(Sample());
        Reduce(c);
        for (int i = 0; i < 100; i++) Assert.False(Sample());
    }

    private static bool Observe(AdaptiveH264ResolutionController controller, double fps = 9.5,
        double writeMs = 102, bool tcp = true, double seconds = 1, double mbps = 19) =>
        controller.Observe(TimeSpan.FromSeconds(seconds), fps, writeMs, mbps, tcp);

    private static void Reduce(AdaptiveH264ResolutionController controller)
    {
        Assert.False(Observe(controller));
        Assert.False(Observe(controller));
        Assert.True(Observe(controller));
        Assert.Equal(new Size(1920, 1080), controller.OutputSize);
    }

    [Fact]
    public void RealGuestPressureReducesAfterThreeWindowsWithoutChangingTheCeiling()
    {
        var controller = Create();
        Reduce(controller);
        Assert.Equal(new Size(3840, 2160), controller.RequestedSize);
        for (int i = 0; i < 100; i++) Assert.False(Observe(controller));
        Assert.Equal(new Size(1920, 1080), controller.OutputSize);
    }

    [Theory]
    [InlineData(30, 0.1, true)] // Healthy LAN.
    [InlineData(2, 0.1, true)] // Static source or encoder-bound, not network-bound.
    [InlineData(9, 102, false)] // UDP enqueue is not reliable-video backpressure.
    [InlineData(30, 102, true)] // A brief/buffered write does not prove inadequate delivery.
    public void UnrelatedPressureDoesNotReduce(double fps, double writeMs, bool tcp)
    {
        var controller = Create();
        for (int i = 0; i < 20; i++) Assert.False(Observe(controller, fps, writeMs, tcp));
        Assert.False(controller.IsReduced);
    }

    [Fact]
    public void DisabledAdaptivePreservesRequestedSize()
    {
        var controller = Create(enabled: false);
        for (int i = 0; i < 20; i++) Assert.False(Observe(controller));
        Assert.False(controller.IsReduced);
    }

    [Fact]
    public void IsolatedSpikesAndOneLongBlockedWriteDoNotTriggerReduction()
    {
        var controller = Create();
        Assert.False(Observe(controller, seconds: 20));
        Assert.False(Observe(controller, fps: 30, writeMs: 0.1));
        Assert.False(Observe(controller));
        Assert.False(Observe(controller));
        Assert.False(Observe(controller, fps: 30, writeMs: 0.1));
        Assert.False(controller.IsReduced);
    }

    [Theory]
    [InlineData(3840, 2160, 1920, 1080)]
    [InlineData(2560, 1440, 1920, 1080)]
    [InlineData(2160, 3840, 1080, 1920)]
    [InlineData(3440, 1440, 1920, 802)]
    [InlineData(2560, 1600, 1728, 1080)]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(1280, 720, 1280, 720)]
    [InlineData(734, 1600, 734, 1600)]
    public void FullHdCeilingPreservesAspectOrientationAndNeverUpscales(int width, int height, int x, int y)
    {
        Assert.Equal(new Size(x, y), AdaptiveH264ResolutionController.FitFullHd(new Size(width, height)));
    }

    [Fact]
    public void AlreadySmallDesktopIsNeverReduced()
    {
        var controller = new AdaptiveH264ResolutionController(new Size(1280, 720), 30, true);
        for (int i = 0; i < 20; i++) Assert.False(Observe(controller));
    }

    [Fact]
    public void RecoveryRequiresNativeRateHeadroomNotMerelySmooth1080p()
    {
        var controller = Create();
        Reduce(controller);
        for (int i = 0; i < 120; i++) Assert.False(Observe(controller, fps: 30, writeMs: 10));
        Assert.True(controller.IsReduced);
        for (int i = 0; i < 9; i++) Assert.False(Observe(controller, fps: 30, writeMs: 1));
        Assert.True(Observe(controller, fps: 30, writeMs: 1));
        Assert.False(controller.IsReduced);
    }

    [Fact]
    public void FailedUpgradeDoesNotPeriodicallyCongestTheSameSessionAgain()
    {
        var controller = Create();
        Reduce(controller);
        for (int i = 0; i < 44; i++) Assert.False(Observe(controller, fps: 30, writeMs: 1));
        Assert.True(Observe(controller, fps: 30, writeMs: 1));
        Reduce(controller);
        for (int i = 0; i < 3600; i++) Assert.False(Observe(controller, fps: 30, writeMs: 1));
        Assert.True(controller.IsReduced);
        // A new session still starts with the user's configured native ceiling.
        Assert.False(Create().IsReduced);
    }

    [Fact]
    public void MissingOrNonFiniteMetricsResetEvidence()
    {
        var controller = Create();
        Assert.False(Observe(controller));
        Assert.False(Observe(controller));
        Assert.False(Observe(controller, fps: double.NaN));
        Assert.False(Observe(controller));
        Assert.False(Observe(controller));
        Assert.False(Observe(controller, mbps: 0));
        Assert.False(controller.IsReduced);
    }
}
