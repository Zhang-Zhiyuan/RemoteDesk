using Xunit;

namespace RemoteDesk.Tests;

public sealed class DirectSshLoginTests
{
    private const string Device = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string Address = "192.0.2.45";
    private static readonly string Pin = new('a', 64);

    [Fact]
    public void ReportedPortRequiresAnUnambiguousAddressDeviceAndListener()
    {
        var valid = new DiscoveredHost("Lab", Address, 40565, "", true, false, "Windows",
            RemoteDeviceCapabilities.DeviceIdentity, DeviceId: Device) { WindowsSshPort = 2223 };
        int? Match(params DiscoveredHost[] rows) => DirectSshLogin.ReportedPort(rows, Address, 40565, Device);
        Assert.Equal(2223, Match(valid, valid));
        Assert.Equal(0, Match(valid with { WindowsSshPort = 0 }));
        Assert.Null(Match(valid, valid with { WindowsSshPort = 22 }));
        Assert.Null(Match(valid with { DeviceId = Guid.NewGuid().ToString() }, valid with { Port = 40566 },
            valid with { Address = "192.0.2.46" }, valid with { Platform = "Linux" }));
    }

    [Fact]
    public void ReusingALoginKeepsTheTrustedHostAndCannotCrossDeviceOrServer()
    {
        var profile = new SshTerminalProfile(SshTerminalLauncher.HostKeyAlias(Pin, Device), "alice", null);
        DirectSshLogin? Get(string? id = Device, string? pin = null, int? port = 2223, string host = Address)
            => DirectSshLogin.FromProfile([profile], pin ?? Pin, id, host, port, "Windows");
        var login = Assert.IsType<DirectSshLogin>(Get());
        Assert.Equal(profile.HostKeyAlias, login.TrustedHostAlias);
        Assert.Equal(new DirectSshTarget(Address, 2223, "alice"), login.Target);
        Assert.Equal(login.Id, Get()!.Id);
        Assert.NotEqual(login.Id, Get(port: 2224)!.Id);
        Assert.Null(Get(pin: new string('f', 64)));
        Assert.Null(Get(Guid.NewGuid().ToString()));
        Assert.Null(Get(null));
        Assert.Null(Get(port: 0));
        Assert.Null(Get(port: null));
        Assert.Null(Get(host: "invalid host"));
        Assert.Null(DirectSshLogin.FromProfile([profile], Pin, Device, Address, 22, "WSL"));
    }

    [Fact]
    public void DirectPairingIsNotOverwrittenByManualLoginOrAppliedToAMovedEndpoint()
    {
        var id = Guid.NewGuid();
        var history = new DirectSshPreference(Address, false, new(Address, 2223, "alice"))
            { DeviceId = Device, PairingId = id, PairingDeskPort = 40565 };
        var manual = history with { PairingId = null, Target = new(Address, 2223, "manual") };
        Assert.NotEqual(history.Key, manual.Key);
        string root = Path.Combine(Path.GetTempPath(), "RemoteDesk-IP-test-" + Guid.NewGuid().ToString("N"));
        string path = WindowsSshClientIdentity.DirectPath(id, false, root);
        DirectSshLogin? Get(string? device = Device, int port = 40565, string address = Address, int? reported = 2223)
            => DirectSshLogin.FromPairing(history, address, port, device, reported, root);
        Assert.Null(Get());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, "fixture only");
            Assert.Equal(path, Get()!.IdentityFile);
            Assert.Equal(id, Get()!.Preference(40565, Device, 2223).PairingId);
            Assert.Null(Get(null));
            Assert.Null(Get(Guid.NewGuid().ToString()));
            Assert.Null(Get(port: 40566));
            Assert.Null(Get(address: "192.0.2.46"));
            Assert.Null(Get(reported: 0));
            Assert.Null(Get(reported: 2224));
            Assert.Null(DirectSshLogin.FromPairing(history with { Wsl = true }, Address, 40565, Device, 2223, root));
        }
        finally { Directory.Delete(root, true); }
    }
}
