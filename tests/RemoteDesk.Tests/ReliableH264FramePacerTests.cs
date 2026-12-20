using System.Diagnostics;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class ReliableH264FramePacerTests
{
    private static bool Observe(ReliableH264FramePacer p, double fps = 18, double writeMs = 48,
        double seconds = 1, bool tcp = true) => p.Observe(TimeSpan.FromSeconds(seconds), fps, writeMs, tcp);

    private static ReliableH264FramePacer Reduced()
    {
        var p = new ReliableH264FramePacer(30, true);
        Assert.False(Observe(p));
        Assert.False(Observe(p));
        Assert.True(Observe(p));
        Assert.Equal(15, p.FramesPerSecond);
        return p;
    }

    [Fact]
    public void MeasuredRedmiBackpressureLeavesHeadroomWithoutRestartingEncoder() => Reduced();

    [Theory]
    [InlineData(30, 0.1, true)]
    [InlineData(2, 200, true)] // Static desktop; only 40% writing.
    [InlineData(18, 0.1, true)] // Slow encoder, not a slow socket.
    [InlineData(30, 48, true)] // Full rate; one buffered write is not capacity.
    [InlineData(18, 48, false)]
    public void NoReductionWithoutSustainedReliableSocketPressure(double fps, double writeMs, bool tcp)
    {
        var p = new ReliableH264FramePacer(30, true);
        for (int i = 0; i < 30; i++) Assert.False(Observe(p, fps, writeMs, tcp: tcp));
        Assert.False(p.IsLimited);
    }

    [Fact]
    public void DisabledAndHealthyModesDoNotDoublePaceTheCaptureClock()
    {
        var disabled = new ReliableH264FramePacer(30, false);
        var healthy = new ReliableH264FramePacer(30, true);
        for (int i = 0; i < 30; i++)
        {
            Assert.False(Observe(disabled));
            Assert.True(disabled.TryBeginFrame(1));
            disabled.CommitFrame();
            Assert.True(healthy.TryBeginFrame(1));
            healthy.CommitFrame();
        }
    }

    [Fact]
    public void OneLongWriteAndIsolatedSpikesDoNotReduce()
    {
        var p = new ReliableH264FramePacer(30, true);
        Assert.False(Observe(p, seconds: 20));
        Assert.False(Observe(p, 30, 0.1));
        Assert.False(Observe(p));
        Assert.False(Observe(p));
        Assert.False(Observe(p, 30, 0.1));
        Assert.False(p.IsLimited);
    }

    [Fact]
    public void AdmissionDropsOldFramesWithoutSleepingOrQueuingAndRecoveryIsImmediate()
    {
        var p = Reduced();
        long start = Stopwatch.Frequency;
        long interval = Stopwatch.Frequency / p.FramesPerSecond;
        Assert.True(p.TryBeginFrame(start));
        p.CommitFrame();
        Assert.False(p.TryBeginFrame(start + interval / 2));
        Assert.True(p.TryBeginFrame(start + interval / 2, recoveryRequested: true));
        p.CommitFrame();
        Assert.False(p.TryBeginFrame(start + interval));
        Assert.True(p.TryBeginFrame(start + interval * 20));
        p.CommitFrame();
        Assert.False(p.TryBeginFrame(start + interval * 20 + 1));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(45)]
    public void SubMillisecondSourceJitterKeepsTheTargetCadence(int target)
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        if (target == 45)
            for (int i = 0; i < 4; i++)
                p.Observe(TimeSpan.FromSeconds(1), 30, .1, true, new(30, 0, 30, 10, true));
        Assert.Equal(target, p.FramesPerSecond);
        var random = new Random(9);
        int sent = 0, previous = -1;
        for (int i = 0; i < 3600; i++)
        {
            long at = Stopwatch.Frequency + (long)(Stopwatch.Frequency *
                (i / 60d + (random.NextDouble() - .5) * .0008));
            if (!p.TryBeginFrame(at)) continue;
            Assert.False(p.IsRetry);
            if (previous != -1) Assert.InRange(i - previous, target == 30 ? 2 : 1, 2);
            previous = i;
            p.CommitFrame();
            sent++;
        }
        Assert.Equal(target * 60, sent);
    }

    [Fact]
    public void ANewPeriodAfterARefusalDoesNotCountAsAnotherReplacement()
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        long start = Stopwatch.Frequency;
        Assert.True(p.TryBeginFrame(start));
        Assert.True(p.TryBeginFrame(start + Stopwatch.Frequency / 60));
        Assert.True(p.IsRetry);
        Assert.True(p.TryBeginFrame(start + Stopwatch.Frequency * 33 / 1000));
        Assert.False(p.IsRetry);
        p.CommitFrame();
        Assert.False(p.TryBeginFrame(start + Stopwatch.Frequency * 34 / 1000));
    }

    [Fact]
    public void ReleasedCreditAdmitsTheNextFreshFrameWithoutBurstOrDuplicatePressure()
    {
        var p = new ReliableH264FramePacer(60, true, adaptiveRelay: true);
        var w = new ReliableVideoSendWindow();
        static long At(int ms) => Stopwatch.Frequency * ms / 1000;
        bool TrySend(int ms)
        {
            if (!p.TryBeginFrame(At(ms))) return false;
            if (!w.TryReserve(1000, ms, out _, retry: p.IsRetry)) return false;
            p.CommitFrame();
            return true;
        }
        for (int i = 1; i <= 6; i++)
        {
            Assert.True(w.TryReserve(1000, i * 100, out _));
            Assert.True(w.Observe(new(i, i * 1000), i * 100 + 10));
        }
        Assert.True(TrySend(1000));
        Assert.True(TrySend(1034));
        Assert.True(TrySend(1067));
        Assert.False(TrySend(1100)); // Oldest frame exceeds the latency budget.
        var credit = w.CreditAfterDenial();
        Assert.False(w.Observe(new(9, 8999), 1101));
        Assert.False(credit.IsCancellationRequested);
        Assert.False(TrySend(1102));
        Assert.True(p.IsRetry);
        Assert.True(w.Observe(new(9, 9000), 1105));
        Assert.True(credit.IsCancellationRequested);
        Assert.True(w.CreditAfterDenial().IsCancellationRequested);
        Assert.True(TrySend(1117));
        Assert.False(TrySend(1134));
        Assert.True(TrySend(1150));
        Assert.Equal(2, w.DroppedFrames);
        Assert.Equal(1, w.TakeRelayRateSample(1150).Rejected);
    }

    [Fact]
    public void SlowRecoveryRequiresTenComfortableWindowsPerOneFps()
    {
        var p = Reduced();
        for (int i = 0; i < 9; i++) Assert.False(Observe(p, 15, 0.1));
        Assert.True(Observe(p, 15, 0.1));
        Assert.Equal(16, p.FramesPerSecond);
        Assert.False(Observe(p, 16, 0.1));
        Assert.False(Observe(p, 1, 0.1)); // Source silence breaks evidence.
        for (int i = 0; i < 9; i++) Assert.False(Observe(p, 16, 0.1));
        Assert.True(Observe(p, 16, 0.1));
        Assert.Equal(17, p.FramesPerSecond);
    }

    [Fact]
    public void RecoveryProbeCannotKeepQueuesFullJustBecauseNearlyAllFramesArrive()
    {
        var p = Reduced();
        for (int i = 0; i < 20; i++) Observe(p, p.FramesPerSecond, 0.1);
        Assert.Equal(17, p.FramesPerSecond);
        Assert.False(Observe(p, 17, 45));
        Assert.False(Observe(p, 17, 45));
        Assert.True(Observe(p, 17, 45));
        Assert.Equal(14, p.FramesPerSecond);
    }

    [Theory]
    [InlineData(double.NaN, 48)]
    [InlineData(18, double.PositiveInfinity)]
    [InlineData(0, 48)]
    [InlineData(18, -1)]
    public void InvalidSampleBreaksPressureEvidence(double fps, double writeMs)
    {
        var p = new ReliableH264FramePacer(30, true);
        Assert.False(Observe(p));
        Assert.False(Observe(p));
        Assert.False(Observe(p, fps, writeMs));
        Assert.False(Observe(p));
        Assert.False(p.IsLimited);
    }
}
