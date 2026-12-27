using System.Diagnostics;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class HeartbeatRoundTripTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlappingPingsDoNotTurnALatePongIntoAFastSample(bool coalesced)
    {
        long second = Stopwatch.Frequency;
        var tracker = new HeartbeatRoundTrip();
        Assert.Null(tracker.Received(0));
        tracker.Sent(0);
        tracker.Sent(5 * second);
        tracker.Sent(10 * second);
        Assert.Null(tracker.Received(10 * second + 1));
        if (!coalesced) Assert.Null(tracker.Received(11 * second));
        tracker.Sent(15 * second);
        Assert.Equal(TimeSpan.FromSeconds(1), tracker.Received(16 * second));
        Assert.Null(tracker.Received(17 * second));
    }

    [Fact]
    public void NewConnectionIsIndependentOfOldOutstandingPing()
    {
        var oldConnection = new HeartbeatRoundTrip();
        var current = new HeartbeatRoundTrip();
        oldConnection.Sent(0);
        current.Sent(Stopwatch.Frequency);
        Assert.Equal(TimeSpan.FromSeconds(2), oldConnection.Received(2 * Stopwatch.Frequency));
        Assert.Equal(TimeSpan.FromSeconds(1), current.Received(2 * Stopwatch.Frequency));
    }
}
