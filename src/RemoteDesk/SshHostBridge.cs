using System.Net;
using System.Net.Sockets;

namespace RemoteDesk;

internal static class SshHostBridge
{
    internal static async Task RunAsync(Stream relay, IDisposable relayOwner, RelaySshHostOptions options,
        string deviceId, CancellationToken cancellationToken, WslSshTarget? distro = null, byte[]? sentNonce = null)
    {
        if (!options.IsAvailable) throw new InvalidOperationException("本机未开启 SSH 中继。");
        using (relayOwner)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            byte[]? challenge = null;
            if (!await SshGateProtocol.AuthenticateServerAsync(relay, options.DeviceKey, deviceId, deadline.Token,
                sentNonce, value => challenge = value).ConfigureAwait(false)) return;
            if (distro is not null) deadline.CancelAfter(TimeSpan.FromSeconds(16));
            Stream? local = null;
            byte[]? digest = null;
            try
            {
                try
                {
                    // No address or port from the requesting peer is accepted.
                    if (distro is not null)
                        local = await WslSshBridge.OpenAsync(distro, deadline.Token,
                            challenge == null ? null : value => digest = value).ConfigureAwait(false);
                    else if (options.UseSystemSsh)
                        local = await WindowsSshService.ConnectAsync(options.Port, deadline.Token).ConfigureAwait(false);
                    else
                        local = (await ConnectLoopbackAsync(options.Port, deadline.Token).ConfigureAwait(false)).GetStream();
                }
                catch (Exception ex) when (ex is SocketException or IOException or System.ComponentModel.Win32Exception or
                    System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
                {
                    byte reason = distro is not null ? (byte)3 : ex is WindowsSshService.Unavailable failure ? failure.Reason : (byte)2;
                    await relay.WriteAsync(new byte[] { reason }, deadline.Token).ConfigureAwait(false);
                    return;
                }
                if (challenge != null && distro == null && options.UseSystemSsh)
                    digest = SshGateProtocol.ReadHostDigest(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh", "ssh_host_ed25519_key.pub"));
                byte[] ready = challenge == null ? [1] : SshGateProtocol.ReviewResponse(options.DeviceKey, deviceId, challenge, digest);
                await relay.WriteAsync(ready, deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                await RelayStreamBridge.RunAsync(relay, local, relayOwner, local, cancellationToken).ConfigureAwait(false);
            }
            finally { local?.Dispose(); }
        }
    }

    private static async Task<TcpClient> ConnectLoopbackAsync(int port, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            client.NoDelay = true;
            await client.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
            return client;
        }
        catch (SocketException) when (Socket.OSSupportsIPv6)
        {
            client.Dispose();
            client = new TcpClient(AddressFamily.InterNetworkV6);
            try
            {
                client.NoDelay = true;
                await client.ConnectAsync(IPAddress.IPv6Loopback, port, token).ConfigureAwait(false);
                return client;
            }
            catch { client.Dispose(); throw; }
        }
        catch { client.Dispose(); throw; }
    }
}
