using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk;

// A desktop secret authorizes a pairing request, never an sshd password.
// A relay identity can be used on a LAN only with the same pinned SSH host.
internal sealed record DirectSshLogin(Guid Id, DirectSshTarget Target, string? IdentityFile, string? TrustedHostAlias)
{
    internal static int? ReportedPort(IEnumerable<DiscoveredHost> found, string address, int deskPort, string id)
    {
        var ports = found.Where(d => d.Port == deskPort && DirectSshTarget.SameHost(d.Address, address) &&
                RemoteDeviceIdentity.Same(d.DeviceId, id) && d.Platform == RemoteDevicePlatforms.Windows &&
                d.WindowsSshPort is >= 0 and <= 65535)
            .Select(d => d.WindowsSshPort).Distinct().Take(2).ToArray();
        return ports.Length == 1 ? ports[0] : null;
    }

    internal static DirectSshLogin? FromPairing(DirectSshPreference? previous, string host, int deskPort,
        string? deviceId, int? reportedPort, string? root = null)
    {
        if (previous is not { Wsl: false, PairingId: Guid id, Target.Port: > 0 } ||
            id == Guid.Empty || previous.PairingDeskPort != deskPort || reportedPort == 0 ||
            !SshTerminalLauncher.IsValidUsername(previous.Target.Username) ||
            !DirectSshTarget.SameHost(host, previous.Device) ||
            !DirectSshTarget.SameHost(host, previous.Target.Host) ||
            (previous.DeviceId != null || deviceId != null) && !RemoteDeviceIdentity.Same(previous.DeviceId, deviceId) ||
            reportedPort is > 0 && previous.Target.Port != reportedPort) return null;
        var path = WindowsSshClientIdentity.DirectPath(id, previous.RepairKey, root);
        if (!SshTerminalProfile.HasUsableIdentity(path)) return null;
        try { return new(id, DirectSshTarget.Create(host, previous.Target.Port.ToString()!, previous.Target.Username), path, null); }
        catch (ArgumentException) { return null; }
    }

    internal static DirectSshLogin? FromProfile(IEnumerable<SshTerminalProfile> profiles, string? pin,
        string? deviceId, string host, int? sshPort, string? platform)
    {
        if (platform is not (RemoteDevicePlatforms.Windows or RemoteDevicePlatforms.Linux) ||
            RemoteDeviceIdentity.Normalize(deviceId) is not string id || string.IsNullOrWhiteSpace(pin) ||
            sshPort is not (> 0 and <= 65535)) return null;
        string alias;
        try { alias = SshTerminalLauncher.HostKeyAlias(pin, id); }
        catch (ArgumentException) { return null; }
        var profile = profiles.FirstOrDefault(p => p.HostKeyAlias == alias);
        if (profile is null || !SshTerminalLauncher.IsValidUsername(profile.Username) ||
            profile.Username.StartsWith('-') || !SshTerminalProfile.HasUsableIdentity(profile.IdentityFile)) return null;
        DirectSshTarget target;
        try { target = DirectSshTarget.Create(host, sshPort.ToString()!, profile.Username); }
        catch (ArgumentException) { return null; }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"direct\n{alias}\n{target.Host}\n{target.Port}\n{target.Username}"));
        return new(new Guid(hash.AsSpan(0, 16)), target, profile.IdentityFile, alias);
    }

    internal DirectSshPreference Preference(int deskPort, string? deviceId, int? reportedPort)
        => new(Target.Host, false, Target)
        {
            DeviceId = deviceId, UseReportedPort = Target.Port == reportedPort,
            PairingId = TrustedHostAlias is null ? Id : null,
            PairingDeskPort = TrustedHostAlias is null ? deskPort : null,
            RepairKey = TrustedHostAlias is null && string.Equals(IdentityFile,
                WindowsSshClientIdentity.DirectPath(Id, true), StringComparison.OrdinalIgnoreCase)
        };
}
