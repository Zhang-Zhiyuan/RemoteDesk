using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class SshConfigurationRaceTests
{
    [Fact]
    public async Task ReplacementWaitsForClosingBridgeWithoutExceedingLimit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new RelayConnectionOptions("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            new string('a', 64), new string('b', 64), Guid.NewGuid().ToString("D"));
        using var host = new RelayHostConnector(sshOptionsProvider: () => new RelaySshHostOptions(true, 22, "test"));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var slots = (SemaphoreSlim)typeof(RelayHostConnector).GetField("_sshSlots", flags)!.GetValue(host)!;
        int limit = slots.CurrentCount;
        for (int i = 0; i < limit; i++) Assert.True(slots.Wait(0));
        typeof(RelayHostConnector).GetMethod("StartSshBridge", flags)!.Invoke(host,
            [options, Guid.NewGuid().ToString("D"), timeout.Token, null]);
        Assert.True(host.HasActiveBridges);
        Assert.False(listener.Pending());
        slots.Release();
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
        Assert.Equal(0, slots.CurrentCount);
        accepted.Dispose();
        while (host.HasActiveBridges) await Task.Delay(10, timeout.Token);
        Assert.Equal(1, slots.CurrentCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RevocationBetweenSnapshotAndBridgePublicationCancelsBeforeNetwork(bool disable)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var original = new RelaySshHostOptions(true, 22, "old-device-key");
        var current = original;
        RelayHostConnector? host = null;
        CancellationToken? bridgeToken = null;
        int reads = 0;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        MethodInfo refresh = typeof(RelayHostConnector).GetMethod("RefreshSshConfiguration", flags)!;
        FieldInfo bridges = typeof(RelayHostConnector).GetField("_sshBridges", flags)!;
        RelaySshHostOptions ReadOptions()
        {
            if (++reads == 1)
            {
                // Reproduce the exact ordering without a timing-dependent sleep:
                // capture old config, revoke + refresh before publication, then
                // return the now stale snapshot to StartSshBridge.
                current = disable ? original with { Enabled = false }
                    : original with { DeviceKey = "replacement-device-key" };
                refresh.Invoke(host, null);
                return original;
            }
            foreach (object state in ((IDictionary)bridges.GetValue(host)!).Values)
            {
                var cancellation = (CancellationTokenSource)state.GetType()
                    .GetProperty("Cancellation", flags)!.GetValue(state)!;
                bridgeToken = cancellation.Token;
            }
            return current;
        }
        using (host = new RelayHostConnector(sshOptionsProvider: ReadOptions))
        {
            var options = new RelayConnectionOptions("127.0.0.1",
                ((IPEndPoint)listener.LocalEndpoint).Port, new string('a', 64),
                new string('b', 64), Guid.NewGuid().ToString("D"));
            typeof(RelayHostConnector).GetMethod("StartSshBridge", flags)!.Invoke(host,
                [options, Guid.NewGuid().ToString("D"), CancellationToken.None, null]);
            Assert.NotNull(bridgeToken);
            Assert.True(bridgeToken.Value.IsCancellationRequested);
            Assert.False(listener.Pending());
        }
    }

    [Fact]
    public void SshOnlyDeviceIsNotPresentedAsAReplaceableDesktopSession()
    {
        var device = new RelayOnlineDevice(Guid.NewGuid().ToString("D"), "SSH host", "Linux", null, true, 0)
        { SupportsSsh = true, SupportsDesktop = false };
        Assert.Equal("仅 SSH", device.StatusText);
    }
}
