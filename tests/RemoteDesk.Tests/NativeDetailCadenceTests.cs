using System.Diagnostics;
using System.Drawing;
using RemoteDesk.NativeDetail;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class NativeDetailCadenceTests
{
    private static readonly NativeDetailRequest Full = new(new(1, 1, 1920, 1080), new(0, 0, 1920, 1080), true, true);
    private static readonly long[] Versions = Enumerable.Repeat(1L, Full.Context.TileCount).ToArray();
    private static readonly long Second = Stopwatch.Frequency;
    private static readonly NativeSurfaceManifest Static = new(2, new Size(1920, 1080), Versions);

    private static void Ack(NativeDetailCadence cadence, long now, int page, ulong mask = ulong.MaxValue)
    {
        cadence.Acknowledge(new(Full.Context, 2, 2, 123, mask) { TilePage = page },
            new(Full.Context, 2, Versions), now);
    }

    private static NativeDetailCadence Settle(NativeDetailRequest request)
    {
        var cadence = new NativeDetailCadence(request);
        for (int page = 0; page < 3; page++) Ack(cadence, Second, page);
        Assert.True(cadence.ShouldPublish(Static, Second, 0));
        Assert.True(cadence.ShouldPublish(Static, 2 * Second - 1, 0));
        Ack(cadence, 2 * Second, 0);
        return cadence;
    }

    [Fact]
    public void AllThreePagesAndGpuGraceAreRequiredBeforeSuppressingDuplicates()
    {
        var cadence = new NativeDetailCadence(Full);
        Ack(cadence, Second, 0);
        Ack(cadence, Second, 1);
        Ack(cadence, Second, 2, 0x3F); // 134 of 135
        Assert.True(cadence.ShouldPublish(Static, Second, 0));
        Ack(cadence, 2 * Second, 0);
        Assert.True(cadence.ShouldPublish(Static, 2 * Second, 0));
        Assert.True(cadence.RepeatDue(2 * Second, 2 * Second - Second / 10, 0));
        Ack(cadence, 2 * Second, 2);
        Assert.True(cadence.ShouldPublish(Static, 2 * Second, 0));
        Assert.True(cadence.ShouldPublish(Static, 3 * Second - 1, 0));
        Ack(cadence, 3 * Second, 1);
        Assert.False(cadence.ShouldPublish(Static, 3 * Second, 0));
        Assert.False(cadence.RepeatDue(3 * Second, 3 * Second - Second / 10, 0));
        Assert.False(cadence.RepeatDue(3 * Second, 3 * Second - Second / 4, 0));
        Assert.True(cadence.RepeatDue(3 * Second + Second / 4, 3 * Second, 0));
        Assert.True(cadence.ShouldPublish(Static, 3 * Second + Second / 4, 0));
    }

    [Fact]
    public void ASlowerPreviousEncodeCannotCauseTheNextHeartbeatToBeDropped()
    {
        var cadence = Settle(Full);
        long submitted = 3 * Second;
        long published = submitted + 12 * Second / 1000;
        Ack(cadence, submitted, 1);
        Assert.True(cadence.ShouldPublish(Static, published, 0));
        Assert.False(cadence.RepeatDue(submitted + Second / 4, submitted, 0));
        long next = published + Second / 4;
        Assert.True(cadence.RepeatDue(next, submitted, 0));
        Assert.True(cadence.ShouldPublish(Static, next + 5 * Second / 1000, 0));
    }

    [Fact]
    public void DroppedIdenticalRedrawDoesNotPostponeTheNextStaticHeartbeat()
    {
        var cadence = Settle(Full);
        long published = 2 * Second - 1;
        long next = published + Second / 4;
        Assert.False(cadence.ShouldPublish(Static, next - 1, 0));
        Assert.True(cadence.RepeatDue(next, next - Second / 50, 0));
        Assert.True(cadence.ShouldPublish(Static, next + Second / 100, 0));
    }

    [Fact]
    public void ContinuousIdenticalRepaintsPreserveHeartbeatAndDoNotDelayAnEdit()
    {
        var cadence = Settle(Full);
        long now = 2 * Second;
        var published = new List<long>();
        for (int i = 1; i <= 180; i++)
        {
            now = 2 * Second + i * Second / 60;
            if (cadence.ShouldPublish(Static, now, 0))
            {
                published.Add(now);
                Ack(cadence, now, published.Count % 3);
            }
        }
        Assert.InRange(published.Count, 11, 12);
        Assert.All(published.Zip(published.Skip(1)), pair =>
            Assert.InRange(pair.Second - pair.First, Second / 4, Second / 4 + Second / 60 + 1));
        var changed = (long[])Versions.Clone();
        changed[0] = 200;
        Assert.True(cadence.ShouldPublish(new(200, Static.Size, changed), now + 1, 0));
    }

    [Fact]
    public void VersionChangeOrMissingProofPublishesImmediately()
    {
        var cadence = Settle(Full);
        Assert.False(cadence.ShouldPublish(Static, 2 * Second, 0));
        long[] changed = (long[])Versions.Clone();
        changed[cadence.Tiles[^1]] = 3;
        Assert.True(cadence.ShouldPublish(new(3, Static.Size, changed), 2 * Second + 1, 0));
        Assert.True(cadence.RepeatDue(2 * Second + Second / 10, 2 * Second, 0));
    }

    [Fact]
    public void InputOldReceiptsAndEvictionRestoreNormalCadence()
    {
        var cadence = Settle(Full);
        Assert.True(cadence.RepeatDue(2 * Second, 2 * Second - Second / 10, 2 * Second));
        Assert.True(cadence.ShouldPublish(Static, 2 * Second, 2 * Second));
        cadence = Settle(Full);
        Assert.True(cadence.RepeatDue(4 * Second, 4 * Second - Second / 10, 0));
        Assert.True(cadence.ShouldPublish(Static, 4 * Second, 0));
        cadence = Settle(Full);
        Ack(cadence, 2 * Second, 1, 0);
        Assert.True(cadence.ShouldPublish(Static, 2 * Second, 0));
    }

    [Fact]
    public void PartialCoverageNeverHidesRepaintsAndNewRequestsNeverInheritReceipts()
    {
        var partial = Settle(Full with { Viewport = new(0, 0, 256, 128) });
        Assert.True(partial.ShouldPublish(Static, 2 * Second, 0));
        var next = Settle(Full with { Context = Full.Context with { Request = 2 } });
        Assert.False(next.Confirmed(0, 1));
        Assert.True(next.ShouldPublish(Static, 2 * Second, 0));
        var old = Settle(Full with { Extended = false });
        Assert.True(old.RepeatDue(2 * Second, 2 * Second - 1, 0));
        Assert.True(old.ShouldPublish(Static, 2 * Second, 0));
    }
}
