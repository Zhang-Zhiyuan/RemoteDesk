using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteDesk;

// This is a request for local review. It never opens a desktop, issues SSH
// commands or accepts a username, credential path or authorization scope from
// a peer. Only the locally approved operation may commit, after a live ACK.
internal static class WindowsSshPairing
{
    internal sealed record Target(string Host, int DeskPort, string? DeviceId, RelayConnectionOptions? Relay = null);
    internal sealed record Request(string Computer, WindowsSshPublicKey Key, string Code);
    internal sealed record Reply(string Status, string? Username = null, int? Port = null);
    internal delegate Task<Reply> Commit(CancellationToken token);
    internal delegate Task<Commit?> Review(Request request, CancellationToken token);
    private sealed record Offer(string DeviceId, string Computer, string PublicKey, string Nonce, bool WaitForClose = false);
    private const int MaxPacket = 24576;

    internal static string CodeFor(WindowsSshPublicKey key, string nonce) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key.Text + "\n" + nonce)))[..8];

    internal static async Task<Reply> RequestAsync(Target target, string deviceKey, WindowsSshPublicKey key,
        Action<string> code, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) throw new ArgumentException("请填写 RemoteDesk 设备密钥。");
        string? expected = target.Relay?.DeviceId ?? target.DeviceId;
        SelfConnectionGuard.RejectLocalDevice(expected);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        var token = timeout.Token;
        using var client = target.Relay == null
            ? await DualStackConnector.ConnectAsync(target.Host, target.DeskPort, c => c.NoDelay = true, token)
            : new TcpClient();
        if (target.Relay is null) SelfConnectionGuard.RejectLocalPeer(client.Client);
        else await RelayTunnelClient.ConnectViewerIntoAsync(client, target.Relay, token);
        var stream = client.GetStream();
        using var session = await Protocol.AuthenticateClientAsync(stream, deviceKey, token, sshPairing: true);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        return await ExchangeAsync(stream, session, expected, key, code, token);
    }

    internal static async Task<Reply> ExchangeAsync(NetworkStream stream, SecureSession session, string? deviceId,
        WindowsSshPublicKey key, Action<string> code, CancellationToken token)
    {
        using var mutex = new SemaphoreSlim(1);
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var offer = new Offer(deviceId ?? "", Environment.MachineName, key.Text, nonce);
        await SendAsync(stream, session, mutex, offer, token);
        code(CodeFor(key, nonce));
        var reply = await ReadAsync<Reply>(stream, session, token);
        if (reply.Status == "reviewed")
        {
            token.ThrowIfCancellationRequested();
            await SendAsync(stream, session, mutex, nonce, token);
            reply = await ReadAsync<Reply>(stream, session, token);
            if (reply.Status == "paired" && SshTerminalLauncher.IsValidUsername(reply.Username)
                && !reply.Username!.StartsWith('-') && reply.Port is null or >= 1 and <= 65535)
                return reply;
        }
        throw new IOException(reply.Status switch
        {
            "wrong-device" => "目标设备已变化，请刷新设备列表，核对后重试。",
            "disabled" => "被控电脑未启用 Windows SSH 或服务未就绪。请在该电脑检查「被控端 → SSH 登录」。",
            "busy" => "请先结束目标上的远控会话、解锁电脑，并等待其他配对结束。",
            "declined" => "被控电脑未同意这次配对，未新增授权。",
            "failed" => "授权未完成。请在被控电脑查看 SSH 登录提示，原有设置保留。",
            _ => "无法核对配对结果，请检查两端版本。"
        });
    }

    internal static async Task ServeAsync(NetworkStream stream, SecureSession session, string localId,
        Review? review, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        using var mutex = new SemaphoreSlim(1);
        Task Send(string status) => SendAsync(stream, session, mutex, new Reply(status), token);
        var offer = await ReadAsync<Offer>(stream, session, token);
        if (offer.DeviceId != "" && !RemoteDeviceIdentity.Same(offer.DeviceId, localId))
        { await Send("wrong-device"); return; }
        if (review == null) { await Send("disabled"); return; }
        if (offer.Nonce is not { Length: 32 } || !offer.Nonce.All(char.IsAsciiHexDigit) ||
            offer.Computer is not { Length: >= 1 and <= 63 } ||
            !offer.Computer.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-') ||
            offer.PublicKey is not { Length: > 0 and <= 16384 })
            throw new InvalidDataException("配对请求无效。");
        var key = WindowsSshPublicKey.Parse(offer.PublicKey);
        if (key.Text != offer.PublicKey) throw new InvalidDataException("配对公钥格式无效。");
        var request = new Request(offer.Computer, key, CodeFor(key, offer.Nonce));
        timeout.CancelAfter(TimeSpan.FromSeconds(62));
        var commit = await review(request, token);
        if (commit == null) { await Send("declined"); return; }
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        await Send("reviewed");
        if (await ReadAsync<string>(stream, session, token) != offer.Nonce)
            throw new InvalidDataException("配对确认无效。");
        token.ThrowIfCancellationRequested();
        await SendAsync(stream, session, mutex, await commit(token), token);
        // A relay may terminate both directions on the first EOF. Let viewers
        // that opt in close after reading the final result. This is bounded
        // and never affects approval or replays a completed commit.
        if (offer.WaitForClose)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try { _ = await stream.ReadAsync(new byte[1], token); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static Task SendAsync<T>(NetworkStream stream, SecureSession session, SemaphoreSlim mutex, T value, CancellationToken token)
        => Protocol.WriteMessageAsync(stream, MessageType.Control, JsonSerializer.SerializeToUtf8Bytes(value), session, mutex, token);

    private static async Task<T> ReadAsync<T>(NetworkStream stream, SecureSession session, CancellationToken token) where T : class
    {
        var message = await Protocol.ReadMessageAsync(stream, session, token, maximumEncryptedBytes: MaxPacket);
        if (message.Type != MessageType.Control) throw new InvalidDataException("配对消息类型无效。");
        return JsonSerializer.Deserialize<T>(message.PayloadSpan) ?? throw new InvalidDataException("配对消息为空。");
    }
}
