using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk;

// Independent, mutually authenticated device gate. It never activates a desktop
// session. After this gate the original SSH protocol provides its own host-key
// validation, user authentication and encryption, including through the relay.
internal static class SshGateProtocol
{
    private static readonly byte[] Magic = "RDS1"u8.ToArray();
    internal const int ChallengeLength = 104;
    // Bytes 0..7 remain available for the existing LAN offer. Old clients
    // treat this capability as opaque nonce bytes and use the original gate.
    private static bool OffersReview(byte[] nonce) => nonce.AsSpan(8, 4).SequenceEqual("RDK1"u8);

    internal static byte[] ComputeProof(string deviceKey, string role, string deviceId, byte[] nonce)
    {
        if (role is not ("server" or "client" or "client-lan" or "lan-session" or "client-review" or "client-lan-review" or "host-review") || nonce.Length != 32)
            throw new ArgumentException("Invalid SSH gate proof context.");
        string id = Guid.ParseExact(deviceId, "D").ToString("D");
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes(deviceKey));
        byte[] context = Encoding.UTF8.GetBytes("RemoteDesk SSH gate v1\0" + role + "\0" + id);
        byte[] message = new byte[context.Length + nonce.Length];
        context.CopyTo(message, 0);
        nonce.CopyTo(message, context.Length);
        try { return HMACSHA256.HashData(key, message); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static async Task<byte[]> SendServerChallengeAsync(Stream stream, string deviceKey,
        string deviceId, CancellationToken token, bool offerReview = false)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) throw new InvalidOperationException("请先设置设备密钥。");
        string id = Guid.ParseExact(deviceId, "D").ToString("D");
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        if (offerReview) "RDK1"u8.CopyTo(nonce.AsSpan(8));
        byte[] challenge = new byte[ChallengeLength];
        Magic.CopyTo(challenge, 0);
        nonce.CopyTo(challenge, 4);
        Encoding.ASCII.GetBytes(id).CopyTo(challenge, 36);
        ComputeProof(deviceKey, "server", id, nonce).CopyTo(challenge, 72);
        await stream.WriteAsync(challenge, token).ConfigureAwait(false);
        return nonce;
    }

    internal static async Task<bool> AuthenticateServerAsync(Stream stream, string deviceKey,
        string deviceId, CancellationToken token, byte[]? sentNonce = null, Action<byte[]>? reviewRequest = null)
    {
        byte[] nonce = sentNonce ?? await SendServerChallengeAsync(stream, deviceKey, deviceId, token, reviewRequest != null).ConfigureAwait(false);
        byte[] reply = new byte[32];
        await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        if (reviewRequest != null && OffersReview(nonce) &&
            CryptographicOperations.FixedTimeEquals(reply, ComputeProof(deviceKey, "client-review", deviceId, nonce)))
        {
            byte[] challenge = new byte[64];
            nonce.CopyTo(challenge, 0);
            await stream.ReadExactlyAsync(challenge.AsMemory(32), token).ConfigureAwait(false);
            reviewRequest(challenge);
            return true;
        }
        bool valid = CryptographicOperations.FixedTimeEquals(reply, ComputeProof(deviceKey, "client", deviceId, nonce));
        if (!valid) await stream.WriteAsync(new byte[] { 0 }, token).ConfigureAwait(false);
        return valid;
    }

    // Bind the local .pub digest to both fresh nonces and the selected
    // device. Zero denotes an unavailable file. Never accept a relay hint
    // as a substitute for the SSH handshake or the user's approval.
    internal static byte[] ReviewResponse(string key, string id, byte[] challenge, byte[]? fingerprint)
    {
        if (challenge.Length != 64 || fingerprint is { Length: not 32 }) throw new ArgumentException();
        byte[] digest = fingerprint ?? new byte[32];
        byte[] context = SHA256.HashData([.. challenge, .. digest]);
        return [5, .. digest, .. ComputeProof(key, "host-review", id, context)];
    }

    internal static byte[]? ReadHostDigest(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                return null;
            using var stream = File.OpenRead(path);
            if (stream.Length is < 80 or > 4096) return null;
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            var fields = Encoding.ASCII.GetString(data).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || fields[0] != "ssh-ed25519") return null;
            Span<byte> blob = stackalloc byte[51];
            return Convert.TryFromBase64String(fields[1], blob, out int size) && size == 51 &&
                blob.StartsWith("\0\0\0\vssh-ed25519\0\0\0 "u8) ? SHA256.HashData(blob) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task AuthenticateClientAsync(Stream stream, string deviceKey,
        string deviceId, CancellationToken token)
        => _ = await OpenClientTransportAsync(stream, deviceKey, deviceId, false, token).ConfigureAwait(false);

    internal static async Task<RelayTls.RelayTlsConnection?> OpenClientTransportAsync(Stream stream, string deviceKey,
        string deviceId, bool allowLan, CancellationToken token, Action<string>? deviceFingerprint = null)
    {
        if (string.IsNullOrWhiteSpace(deviceKey)) throw new InvalidOperationException("请输入目标设备密钥，不是 SSH 登录密码。");
        string id = Guid.ParseExact(deviceId, "D").ToString("D");
        byte[] challenge = new byte[ChallengeLength];
        await stream.ReadExactlyAsync(challenge, token).ConfigureAwait(false);
        if (!challenge.AsSpan(0, 4).SequenceEqual(Magic) ||
            !challenge.AsSpan(36, 36).SequenceEqual(Encoding.ASCII.GetBytes(id)))
            throw new InvalidDataException("SSH 通道的设备身份不匹配，已停止连接。");
        byte[] nonce = challenge.AsSpan(4, 32).ToArray();
        if (!CryptographicOperations.FixedTimeEquals(challenge.AsSpan(72, 32), ComputeProof(deviceKey, "server", id, nonce)))
            throw new UnauthorizedAccessException("目标设备密钥错误或设备身份校验失败，尚未发送 SSH 登录凭据。");
        bool review = deviceFingerprint != null && OffersReview(nonce);
        bool tryLan = allowLan && SshLanRoute.Enabled && nonce.AsSpan().StartsWith("RDLAN1\0\0"u8);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        string role = tryLan ? "client-lan" : "client";
        byte[] reply = ComputeProof(deviceKey, review ? role + "-review" : role, id, nonce);
        byte[] random = review ? RandomNumberGenerator.GetBytes(32) : [];
        if (review) reply = [.. reply, .. random];
        await stream.WriteAsync(reply, token).ConfigureAwait(false);
        byte[] status = new byte[1];
        await stream.ReadExactlyAsync(status, token).ConfigureAwait(false);
        if (review && status[0] == 5)
        {
            byte[] payload = new byte[64];
            await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
            byte[] digest = payload[..32];
            byte[] expected = ReviewResponse(deviceKey, id, [.. nonce, .. random], digest);
            if (!CryptographicOperations.FixedTimeEquals(expected.AsSpan(1), payload))
                throw new InvalidDataException("无法验证被控端返回的 SSH 身份，已停止连接。");
            if (digest.Any(b => b != 0))
                deviceFingerprint!("SHA256:" + Convert.ToBase64String(digest).TrimEnd('='));
            if (!tryLan) return null;
            await stream.ReadExactlyAsync(status, token).ConfigureAwait(false);
            if (status[0] == 1) return null;
        }
        else if (review && status[0] is 1 or 4) throw new InvalidDataException("被控端缺少已协商的 SSH 身份核对结果。");
        if (status[0] == 4 && tryLan)
        {
            byte[] offer = new byte[SshLanRoute.OfferSize];
            await stream.ReadExactlyAsync(offer, token).ConfigureAwait(false);
            byte[] sessionKey = ComputeProof(deviceKey, "lan-session", id, nonce);
            try
            {
                var direct = await SshLanRoute.TryOpenAsync(offer, sessionKey,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started), token).ConfigureAwait(false);
                if (direct is null) await stream.WriteAsync(new byte[] { 0 }, token).ConfigureAwait(false);
                return direct;
            }
            finally { CryptographicOperations.ZeroMemory(sessionKey); }
        }
        if (status[0] == 0) throw new UnauthorizedAccessException("目标拒绝了设备密钥。");
        if (status[0] == 2) throw new IOException("目标的 SSH 服务不可达，请检查目标机器的 SSH 服务和本机 SSH 端口。");
        if (status[0] == 3) throw new IOException("所选 WSL 的 SSH 服务不可达。请确认该发行版已运行，并在其中启动 OpenSSH Server。");
        if (status[0] is >= 20 and <= 32) throw new IOException(NativeServiceFailure(status[0]));
        if (status[0] != 1) throw new InvalidDataException("目标返回了未知 SSH 通道状态。");
        return null;
    }

    // Also compiled into the standalone OpenSSH proxy, which has no host-service dependency.
    internal static string NativeServiceFailure(byte reason) => reason switch
    {
        20 => "目标 Windows 尚未安装 OpenSSH Server。",
        21 => "Windows 的 sshd 服务已禁用。请在目标电脑的“公网中继 → 本机 SSH”点“启用 Windows SSH（手动启动）”。",
        22 => "目标 Windows 的 sshd 服务已停止。请在“公网中继 → 本机 SSH”点“检查并准备 Windows SSH”。",
        23 => "目标 Windows 无法确认 OpenSSH 组件或 sshd 服务的监听状态。",
        24 => "目标 Windows 的 sshd 没有可连接的监听端口。",
        25 => "目标 Windows 正在准备 OpenSSH Server，稍后重试。",
        26 => "Windows 未能安装 OpenSSH Server。可挂载与系统版本匹配的「语言和可选功能」介质，再点「检查并准备 Windows SSH」。",
        27 => "目标 Windows 安装 OpenSSH 后需要重启。",
        28 => "Windows OpenSSH 准备失败，请查看被控端的 Windows 事件记录。",
        29 => "Windows SSH 的端口已有监听或端口映射。请在目标电脑为 Windows SSH 配置独立端口。",
        30 => "请在目标电脑检查现有 sshd 服务的路径、配置文件及主机密钥。",
        31 => "安装或启动 Windows OpenSSH 需要在目标电脑以管理员身份运行 RemoteDesk。",
        32 => "Windows 报告已安装 OpenSSH Server，但尚未注册 sshd 服务。请在 Windows 可选功能中检查安装状态。",
        _ => "目标的 SSH 服务不可达。"
    };
}
