using System.Diagnostics;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class AdaptiveRelayVideoTests
{
    private const RemoteVideoCodecs Modern = RemoteVideoCodecs.AdaptiveRelayH264 | RemoteVideoCodecs.H264AnnexB;
    private const RemoteDeviceCapabilities Receipts = RemoteDeviceCapabilities.ReliableVideoFeedback;
    private static readonly RelayRateSample Good = new(27, 0, 37, 14, true);

    [Fact]
    public void OnlyAdaptiveFullHdGpuCaptureWithExplicitRelaySupportCanProbe()
    {
        bool Can(int fps = 60, bool adaptive = true, RemoteVideoCodecs codecs = Modern,
            RemoteDeviceCapabilities caps = Receipts, int w = 1920, int h = 1080, bool gpu = true) =>
            RemoteHostServer.CanProbeRelayRate(fps, adaptive, codecs, caps, new(w, h), gpu);
        Assert.True(Can());
        Assert.True(Can(w: 1080, h: 1920));
        Assert.False(Can(fps: 30));
        Assert.False(Can(adaptive: false));
        Assert.False(Can(w: 3840, h: 2160));
        Assert.False(Can(gpu: false));
        Assert.False(Can(caps: 0));
        Assert.False(Can(caps: Receipts | RemoteDeviceCapabilities.LowLatencyUdpVideo));
        Assert.False(Can(caps: Receipts | RemoteDeviceCapabilities.HighFrameRateH264));
        Assert.False(Can(codecs: RemoteVideoCodecs.H264AnnexB));
        Assert.Equal(RemoteVideoCodecs.Jpeg, RemoteMessageCodec.NormalizeVideoCodecs(RemoteVideoCodecs.AdaptiveRelayH264));
        Assert.Equal(Modern, RemoteMessageCodec.NormalizeVideoCodecs(Modern));
    }

    private static void Step(ReliableH264FramePacer p, int count, RelayRateSample sample, double? actual = null)
    {
        for (int i = 0; i < count; i++)
            p.Observe(TimeSpan.FromSeconds(1), actual ?? p.FramesPerSecond, .1, true, sample);
    }

    [Fact]
    public void FreshReceiptsRequiredForBothStepsAndAPressureEventStartsCooldown()
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        Step(p, 20, default);
        Step(p, 20, Good, 4);
        Step(p, 20, Good with { PeakRoundTripMs = 100 });
        Step(p, 3, Good);
        Assert.Equal(30, p.FramesPerSecond);
        Step(p, 1, Good);
        Assert.Equal(45, p.FramesPerSecond);
        Step(p, 4, Good);
        Assert.Equal(60, p.FramesPerSecond);
        Step(p, 1, Good with { Rejected = 4 }, actual: 40);
        Assert.Equal(30, p.FramesPerSecond);
        Step(p, 12, Good);
        Assert.Equal(30, p.FramesPerSecond);
        Step(p, 1, Good);
        Assert.Equal(45, p.FramesPerSecond);
        Step(p, 1, Good with { PeakQueueMs = 66 });
        Assert.Equal(30, p.FramesPerSecond);
    }

    [Fact]
    public void FailedSixtyProbeKeepsProvenMiddleRateAndSpacesLaterTrials()
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        Step(p, 8, Good);
        foreach (int cooldown in new[] { 10, 20, 30, 30 })
        {
            Assert.Equal(60, p.FramesPerSecond);
            // Simulated 20 Mbps relay with 25 ms base RTT and 1080p IDRs.
            Step(p, 1, new RelayRateSample(32, 5, 75, 31, true), actual: 55);
            Assert.Equal(45, p.FramesPerSecond);
            Step(p, cooldown + 2, Good);
            Assert.Equal(45, p.FramesPerSecond);
            Step(p, 1, Good);
        }

        // A sustained successful trial forgets the previous failed probes.
        Step(p, 10, Good);
        Step(p, 1, Good with { Rejected = 4 }, actual: 54);
        Assert.Equal(45, p.FramesPerSecond);
        Step(p, 13, Good);
        Assert.Equal(60, p.FramesPerSecond);
    }

    [Theory]
    [InlineData(27, 5, 150, 15, true)]
    [InlineData(27, 5, 100, 60, true)]
    [InlineData(27, 16, 64, 12, true)]
    [InlineData(0, 0, 0, 0, false)]
    public void SeriousPressureNeverWaitsForAMiddleRateTrial(int receipts, int rejected, double peak,
        double queue, bool fresh)
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        Step(p, 8, Good);
        Assert.Equal(60, p.FramesPerSecond);
        Step(p, 1, new RelayRateSample(receipts, rejected, peak, queue, fresh), actual: 50);
        Assert.Equal(30, p.FramesPerSecond);
    }

    [Fact]
    public void IdleResumesImmediatelyAtBaseRateAndDoesNotBankEvidence()
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        long now = Stopwatch.Frequency;
        Assert.True(p.TryBeginFrame(now));
        p.CommitFrame();
        Step(p, 8, Good);
        Assert.Equal(60, p.FramesPerSecond);
        Assert.True(p.TryBeginFrame(now * 60));
        p.CommitFrame();
        Assert.Equal(30, p.FramesPerSecond);
        Assert.False(p.TryBeginFrame(now * 60 + 1));
        Assert.True(p.TryBeginFrame(now * 60 + 2, recoveryRequested: true));
        p.CommitFrame();
    }

    [Fact]
    public void LargeNativeJumpWaitsAfterCongestionEvenWithFastLocalWrites()
    {
        var c = new AdaptiveH264ResolutionController(new(3840, 2160), 30, true, startReduced: true);
        bool Tick(RelayRateSample sample) => c.Observe(TimeSpan.FromSeconds(1), 30, .1, 11, true, receiver: sample);
        for (int i = 0; i < 40; i++) Assert.False(Tick(Good));
        Assert.False(Tick(Good with { PeakRoundTripMs = 782 }));
        for (int i = 0; i < 60; i++) Assert.False(Tick(default));
        for (int i = 0; i < 44; i++) Assert.False(Tick(Good));
        Assert.True(Tick(Good));
    }

    [Fact]
    public void HighRateTrialLimitsUnacknowledgedFramesWithoutSpendingOtherEvidence()
    {
        var w = new ReliableVideoSendWindow();
        for (int i = 0; i < 20; i++)
        {
            Assert.True(w.TryReserve(1000, i * 20, out long seq));
            Assert.True(w.Observe(new(seq, seq * 1000), i * 20 + 5));
        }
        Assert.True(w.TryReserve(1000, 400, out _, highRateTrial: true));
        Assert.True(w.TryReserve(1000, 418, out _, highRateTrial: true));
        Assert.False(w.TryReserve(1000, 434, out _, highRateTrial: true));
        Assert.Equal(2, w.PendingFrames);
        var sample = w.TakeRelayRateSample(485);
        Assert.True(sample.Congested);
        Assert.Equal(20, sample.Receipts);
        Assert.Equal(1, sample.Rejected);
        Assert.False(w.TakeRelayRateSample(486).Fresh);
        Assert.True(w.Observe(new(22, 22000), 490));
        Assert.Equal(0, w.PendingFrames);
    }

    [Fact]
    public void CoalescedAcknowledgementsCanSustainSixtyHertzAtTwentyFiveMilliseconds()
    {
        var w = new ReliableVideoSendWindow();
        for (int i = 0; i < 12; i++)
        {
            Assert.True(w.TryReserve(1000, i * 50, out long seq));
            Assert.True(w.Observe(new(seq, seq * 1000, 15), i * 50 + 40));
        }
        for (int i = 0; i < 120; i++)
        {
            long now = 600 + i * 1000 / 60;
            if (i >= 3 && i % 2 == 1)
            {
                long seq = 12 + i - 1;
                Assert.True(w.Observe(new(seq, seq * 1000, 7), now));
            }
            Assert.True(w.TryReserve(1000, now, out _, highRateTrial: true));
            Assert.InRange(w.PendingFrames, 1, 3);
        }
        Assert.Equal(0, w.DroppedFrames);
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        Step(p, 8, Good with { PeakRoundTripMs = 65, PeakQueueMs = 40 });
        Assert.Equal(60, p.FramesPerSecond);
    }
}
