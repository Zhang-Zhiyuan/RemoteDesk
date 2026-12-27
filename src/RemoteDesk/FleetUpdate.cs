using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RemoteDesk;

// Only fixed state codes and the candidate version go on the host heartbeat.
// Do not put exception messages or local process details on the wire.
internal sealed record FleetStatus(
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("percent")] int? Percent = null)
{
    internal static FleetStatus Read(JsonElement device)
    {
        if (!device.TryGetProperty("updateStatus", out var value) || value.ValueKind != JsonValueKind.Object)
            return new("", "");
        string stage = value.TryGetProperty("stage", out var code) && code.ValueKind == JsonValueKind.String ?
            code.GetString()! : "";
        string target = value.TryGetProperty("target", out var version) && version.ValueKind == JsonValueKind.String &&
            version.GetString() is { Length: <= 17 } raw && Version.TryParse(raw, out var parsed) &&
            parsed.Build >= 0 && parsed.Revision == -1 ? parsed.ToString(3) : "";
        int? percent = stage == "download" && value.TryGetProperty("percent", out var progress) &&
            progress.ValueKind == JsonValueKind.Number && progress.TryGetInt32(out int n) && n is >= 0 and <= 100 ? n : null;
        return new(stage, target, percent);
    }

    internal string Display => Stage switch
    {
        "current" => "已是最新",
        "available" => "有新版 · 等待设备上报",
        "unpublished" => "中继暂无此平台的更新包",
        "unsupported" => "当前安装方式不支持自动更新",
        "disabled" => "自动更新已关闭",
        "viewing" => "已暂缓 · 正在控制其他设备",
        "hosting" => "已暂缓 · 正在被控",
        "ssh" => "已暂缓 · SSH 会话中",
        "busy" => "已暂缓 · 设备忙碌",
        "download" => Percent is int p ? $"下载中 {p}%" : "下载中",
        "verify" => "正在校验",
        "install" => "安装中 · 等待重新上线",
        "approval" => "等待本机确认安装",
        "capacity" => "中继下载繁忙 · 等待自动重试",
        "network" => "下载中断 · 稍后重试",
        "invalid" => "签名或更新包校验失败",
        "retry" => "上次安装未完成 · 等待重试",
        "space" => "存储空间不足",
        "failed" => "更新失败 · 请检查设备日志",
        _ => "中继未提供更新状态"
    };
}

internal sealed class FleetDownloadBusyException : IOException
{
    // Stagger retries when the same release was offered to several desktops.
    internal int RetrySeconds { get; } = Random.Shared.Next(15, 31);
}

internal sealed record FleetUpdate(Version Version, string Build, long Size, string Sha256)
{
    internal static readonly Version InstalledVersion = typeof(FleetUpdate).Assembly.GetName().Version!;
    internal const string Platform = "win-x64";
    private static readonly Lazy<EventWaitHandle> RelayReady = new(() => new EventWaitHandle(false,
        EventResetMode.ManualReset, @"Local\RemoteDesk.RelayOnline." + Environment.ProcessId));
    internal static void SignalRelayReady()
    {
        try { RelayReady.Value.Set(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        { System.Diagnostics.Trace.TraceWarning("中继更新健康检查暂不可用：{0}", error.Message); }
    }

    internal static FleetUpdate Verify(JsonElement ticket, X509Certificate2 publisher)
    {
        var version = ticket.GetProperty("version").GetString() ?? "";
        var build = ticket.GetProperty("build").GetString() ?? "";
        var platform = ticket.GetProperty("platform").GetString();
        var size = ticket.GetProperty("size").GetInt64();
        var hash = ticket.GetProperty("sha256").GetString() ?? "";
        if (platform != Platform || !Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z") ||
            !Regex.IsMatch(build, @"\A[0-9]{14}\z") || !Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z") || size is <= 0 or > 268435456)
            throw new InvalidDataException("更新清单格式无效。");
        string signed = string.Join('\n', "RemoteDesk/fleet/v1", version, build, platform, size.ToString(CultureInfo.InvariantCulture), hash);
        using var rsa = publisher.GetRSAPublicKey();
        if (rsa is null || !rsa.VerifyData(Encoding.ASCII.GetBytes(signed), ticket.GetProperty("signature").GetBytesFromBase64(),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new CryptographicException("更新发布者签名无效。");
        return new(Version.Parse(version), build, size, hash);
    }

    internal static X509Certificate2 LoadPublisher()
    {
        using var stream = typeof(FleetUpdate).Assembly.GetManifestResourceStream("RemoteDesk.FleetPublisher.cer")!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return new(memory.ToArray());
    }

    internal static void EnsureDownloadReady(JsonElement response)
    {
        // Earlier servers only sent this exact error text when all download slots were full.
        if (response.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False &&
            (response.TryGetProperty("code", out var code)
                ? code.ValueKind == JsonValueKind.String && (code.ValueEquals("update-busy") || code.ValueEquals("relay-upgrading"))
                : response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                  error.ValueEquals("更新下载繁忙，请稍后重试。")))
            throw new FleetDownloadBusyException();
        RelayTls.EnsureSuccess(response);
    }

    internal async Task DownloadAsync(RelayConnectionOptions options, string path, CancellationToken token,
        Action<int>? progress = null)
    {
        var (client, stream) = await RelayTls.ConnectAsync(options, token).ConfigureAwait(false);
        using (client)
        using (stream)
        {
            await RelayTls.WriteJsonAsync(stream, new { version = 1, role = "update-package", token = options.AccessToken,
                updatePlatform = Platform, sha256 = Sha256 }, token).ConfigureAwait(false);
            using var response = await RelayTls.ReadJsonAsync(stream, token).ConfigureAwait(false);
            EnsureDownloadReady(response.RootElement);
            if (response.RootElement.GetProperty("size").GetInt64() != Size) throw new InvalidDataException("更新大小有误。");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long remaining = Size;
            int previous = 0;
            while (remaining > 0)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("下载未完成。");
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                remaining -= read;
                int percent = (int)((Size - remaining) * 100 / Size);
                if (percent != previous) progress?.Invoke(previous = percent);
            }
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), Sha256, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException("更新包 SHA-256 校验失败。");
        }
    }
}
