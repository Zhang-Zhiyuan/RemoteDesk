using System.Text.Json;
using System.Windows.Forms;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class WindowsHostPowerTests
{
    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"Host\":{}}", true)]
    [InlineData("{\"Host\":{\"KeepAwakeOnAc\":false}}", false)]
    public void UpgradeDefaultsToAcAndRespectsExplicitChoice(string data, bool expected)
    {
        var settings = JsonSerializer.Deserialize<RemoteDeskSettings>(data)!;
        Assert.Equal(expected, settings.Host.KeepAwakeOnAc);
        var saved = JsonSerializer.Serialize(settings);
        Assert.Equal(expected, JsonSerializer.Deserialize<RemoteDeskSettings>(saved)!.Host.KeepAwakeOnAc);
    }

    [Fact]
    public void ListenerReleasesOnBatteryUnknownPowerStopDisableAndExit()
    {
        int requests = 0, releases = 0;
        var power = new WindowsHostPower(() => { requests++; return new Lease(() => releases++); });
        Assert.Equal(HostPowerState.Stopped, power.Update(true, false, PowerLineStatus.Online));
        Assert.Equal(HostPowerState.Disabled, power.Update(false, true, PowerLineStatus.Online));
        Assert.Equal(0, requests);
        foreach (var status in new[] { PowerLineStatus.Offline, PowerLineStatus.Unknown })
        {
            Assert.Equal(HostPowerState.Active, power.Update(true, true, PowerLineStatus.Online));
            power.Update(true, true, PowerLineStatus.Online);
            Assert.Equal(releases + 1, requests);
            Assert.NotEqual(HostPowerState.Active, power.Update(true, true, status));
            Assert.Equal(requests, releases);
        }
        power.Update(true, true, PowerLineStatus.Online);
        power.Update(true, false, PowerLineStatus.Online);
        Assert.Equal(3, releases);
        power.Update(true, true, PowerLineStatus.Online);
        power.Update(false, true, PowerLineStatus.Online);
        Assert.Equal(4, releases);
        power.Update(true, true, PowerLineStatus.Online);
        power.Dispose();
        power.Dispose();
        Assert.Equal(5, releases);
    }

    [Fact]
    public void ResumeReplacesExpiredHandleAndRejectedRequestsCanRetry()
    {
        int attempts = 0, releases = 0;
        using var power = new WindowsHostPower(() => ++attempts == 1 ? null : new Lease(() => releases++));
        Assert.Equal(HostPowerState.Unavailable, power.Update(true, true, PowerLineStatus.Online));
        Assert.Equal(HostPowerState.Active, power.Update(true, true, PowerLineStatus.Online));
        Assert.Equal(HostPowerState.Active, power.Update(true, true, PowerLineStatus.Online, resumed: true));
        Assert.Equal(3, attempts);
        Assert.Equal(1, releases);
        Assert.Equal(HostPowerState.Battery, power.Update(true, true, PowerLineStatus.Offline, resumed: true));
        Assert.Equal(3, attempts);
        Assert.Equal(2, releases);
    }

    private sealed class Lease(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}
