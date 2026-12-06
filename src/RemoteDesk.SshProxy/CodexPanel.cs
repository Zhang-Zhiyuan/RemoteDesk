using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RemoteDesk;

internal static class CodexPanel
{
    private const int MaxFrame = 8 * 1024 * 1024;
    private const int MaxRequest = 256 * 1024;
    private static byte[] Asset(string name)
    {
        using var resource = typeof(CodexPanel).Assembly.GetManifestResourceStream("RemoteDesk.Codex." + name)
            ?? throw new IOException("Codex 会话资源缺失，请重新安装 RemoteDesk。");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static readonly Dictionary<string, string[]> Methods =
        JsonSerializer.Deserialize<Dictionary<string, string[]>>(Asset("protocol.json"))!;

    internal static string RemoteCommand(string system) => system switch
    {
        "windows" => "powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(Encoding.UTF8.GetString(Asset("launch-windows.ps1")))),
        "linux" => "sh -c '" + Encoding.UTF8.GetString(Asset("launch-linux.sh")).Replace("\r\n", "\n").Replace("'", "'\\''") + "'",
        "auto" => "codex -c thread_unload_delay_secs=1 app-server",
        _ => throw new ArgumentException("请选择远端系统。")
    };

    internal static Task OpenAsync(string[] args, CancellationToken stop)
    {
        string[] route;
        string label;
        if (args is ["--codex", var id, _] && Guid.TryParseExact(id, "D", out var guid))
        {
            var profile = SshCommandProfiles.Read(guid);
            route = ["-F", SshCommandProfiles.ManagedConfigPath, "--", profile.Alias];
            label = profile.Username + "@" + profile.Alias;
        }
        else if (args is ["--codex-direct", var host, var port, var user, _])
        {
            var target = DirectSshTarget.Create(host, port == "-" ? "" : port, user == "-" ? "" : user);
            route = target.TerminalArguments();
            label = (target.Username.Length == 0 ? "" : target.Username + "@") + target.Host;
        }
        else throw new ArgumentException("请从目标设备的 SSH 选项打开 Codex 会话。");
        var start = new ProcessStartInfo(SshTerminalLauncher.ExecutablePath) { UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true };
        string[] options = ["-T", "-o", "RemoteCommand=none", "-o", "ClearAllForwardings=yes",
            "-o", "ForwardAgent=no", "-o", "ConnectTimeout=20", ..route, RemoteCommand(args[^1])];
        foreach (string argument in options) start.ArgumentList.Add(argument);
        return ServeAsync(start, label, url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), stop);
    }

    internal static async Task ServeAsync(ProcessStartInfo start, string label, Action<string> open, CancellationToken stop)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Limits.MaxRequestBodySize = MaxRequest; k.Listen(IPAddress.Loopback, 0); });
        await using var app = builder.Build();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var writer = new SemaphoreSlim(1);
        using var ssh = new Process { StartInfo = start };
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        byte[] bearer = Encoding.ASCII.GetBytes("Bearer " + token);
        string authority = "", origin = "", reason = "远端 Codex 已退出。请确认目标系统账号已安装 Codex 并已登录。";
        var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait });
        long lastSeen = Environment.TickCount64;
        int opened = 0;
        app.Run(async context =>
        {
            var req = context.Request;
            var res = context.Response;
            res.Headers.CacheControl = "no-store";
            res.Headers["Referrer-Policy"] = "no-referrer";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            res.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
            if (req.Host.Value != authority) { res.StatusCode = 404; return; }
            string path = req.Path.Value ?? "";
            if (HttpMethods.IsGet(req.Method))
            {
                var asset = path switch { "/" or "/index.html" => ("index.html", "text/html"), "/style.css" => ("style.css", "text/css"),
                    "/app.js" => ("app.js", "application/javascript"), _ => default };
                if (asset.Item1 == null) { res.StatusCode = 404; return; }
                res.ContentType = asset.Item2 + "; charset=utf-8";
                await res.Body.WriteAsync(Asset(asset.Item1), context.RequestAborted);
                return;
            }
            if (!HttpMethods.IsPost(req.Method) || req.Headers.Origin != origin ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(req.Headers.Authorization.ToString()), bearer))
            { res.StatusCode = 403; return; }
            if (!req.HasJsonContentType()) { res.StatusCode = 415; return; }
            if (req.ContentLength is not (> 0 and <= MaxRequest)) { res.StatusCode = 413; return; }
            Interlocked.Exchange(ref lastSeen, Environment.TickCount64);
            res.ContentType = "application/json; charset=utf-8";
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, context.RequestAborted);
            var ct = linked.Token;
            try
            {
                using var incoming = await JsonDocument.ParseAsync(req.Body, cancellationToken: ct);
                if (path == "/api/open")
                {
                    if (Interlocked.Exchange(ref opened, 1) != 0) { res.StatusCode = 409; return; }
                    await JsonSerializer.SerializeAsync(res.Body, new { label }, cancellationToken: ct);
                    return;
                }
                if (Volatile.Read(ref opened) == 0) { res.StatusCode = 409; return; }
                if (path == "/api/events")
                {
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    poll.CancelAfter(TimeSpan.FromSeconds(15));
                    try { await frames.Reader.WaitToReadAsync(poll.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    using var packet = new MemoryStream();
                    using (var json = new Utf8JsonWriter(packet))
                    {
                        json.WriteStartObject(); json.WriteStartArray("messages");
                        int bytes = 0;
                        while (bytes < MaxRequest && frames.Reader.TryRead(out var frame))
                        { json.WriteRawValue(frame, skipInputValidation: true); bytes += frame.Length; }
                        json.WriteEndArray(); json.WriteBoolean("closed", frames.Reader.Completion.IsCompleted);
                        json.WriteString("error", reason); json.WriteEndObject();
                    }
                    await res.Body.WriteAsync(packet.GetBuffer().AsMemory(0, (int)packet.Length), ct);
                    return;
                }
                if (path == "/api/close")
                {
                    await res.WriteAsync("{}", ct);
                    lifetime.Cancel();
                    return;
                }
                if (path != "/api/send") { res.StatusCode = 404; return; }
                var msg = incoming.RootElement;
                if (!Allowed(msg)) { res.StatusCode = 400; return; }
                // Serialize again so a JSON request containing formatting newlines remains one SSH frame.
                var line = JsonSerializer.SerializeToUtf8Bytes(msg);
                await writer.WaitAsync(ct);
                try
                {
                    await ssh.StandardInput.BaseStream.WriteAsync(line, ct);
                    await ssh.StandardInput.BaseStream.WriteAsync("\n"u8.ToArray(), ct);
                    await ssh.StandardInput.BaseStream.FlushAsync(ct);
                }
                finally { writer.Release(); }
                await res.WriteAsync("{}", ct);
            }
            catch (JsonException) when (!res.HasStarted) { res.StatusCode = 400; }
            catch (IOException) when (!res.HasStarted)
            {
                res.StatusCode = 410;
                await JsonSerializer.SerializeAsync(res.Body, new { error = ssh.HasExited ? ExitMessage(ssh.ExitCode) : reason }, cancellationToken: ct);
            }
        });
        await app.StartAsync(stop);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        origin = addresses.Addresses.Single();
        authority = new Uri(origin).Authority;
        ssh.Start();
        async Task ReadFrames()
        {
            try
            {
                var source = ssh.StandardOutput.BaseStream;
                using var frame = new MemoryStream();
                byte[] buffer = new byte[32768];
                int count;
                while ((count = await source.ReadAsync(buffer, lifetime.Token)) != 0)
                {
                    for (int i = 0; i < count;)
                    {
                        int end = Array.IndexOf(buffer, (byte)'\n', i, count - i);
                        int size = (end < 0 ? count : end) - i;
                        if (frame.Length + size > MaxFrame) throw new InvalidDataException();
                        frame.Write(buffer, i, size); i += size;
                        if (end < 0) break;
                        i++;
                        byte[] data = frame.ToArray();
                        using var valid = JsonDocument.Parse(data);
                        if (valid.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
                        await frames.Writer.WriteAsync(data, lifetime.Token);
                        frame.SetLength(0);
                    }
                }
                using var exitWait = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                exitWait.CancelAfter(TimeSpan.FromSeconds(1));
                try { await ssh.WaitForExitAsync(exitWait.Token); reason = ExitMessage(ssh.ExitCode); }
                catch (OperationCanceledException) when (exitWait.IsCancellationRequested) { }
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            { reason = "SSH 输出不符合 Codex 协议或单条消息过大。请核对目标系统和 Codex 版本。"; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally { frames.Writer.TryComplete(); }
        }
        var reader = ReadFrames();
        try
        {
            Console.Error.WriteLine("Codex 会话已打开。首次连接时，请在此窗口核对 SSH 主机指纹或登录。");
            open(origin + "/#" + token);
            while (!lifetime.IsCancellationRequested)
            {
                long idle = Environment.TickCount64 - Interlocked.Read(ref lastSeen);
                if (idle > 180000 || (reader.IsCompleted && Volatile.Read(ref opened) != 0 && idle > 3000)) break;
                await Task.Delay(500, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            lifetime.Cancel();
            if (!ssh.HasExited) ssh.Kill(entireProcessTree: true);
            await reader;
            await app.StopAsync();
        }
    }

    private static string ExitMessage(int code) => code switch
    {
        127 => "SSH 已连接，但此系统账号找不到 Codex。请安装 Codex CLI 或 VS Code 的 Codex 扩展。",
        255 => "SSH 连接或登录失败。请在此设备的 SSH 终端核对主机指纹、账号和端口后重试。",
        _ => "远端 Codex 已退出。请确认目标系统账号已安装 Codex 并已登录。"
    };

    private static bool Allowed(JsonElement msg)
    {
        if (msg.ValueKind != JsonValueKind.Object) return false;
        if (!msg.TryGetProperty("method", out var method))
            return msg.TryGetProperty("id", out _) && (msg.TryGetProperty("result", out _) ^ msg.TryGetProperty("error", out _));
        return method.ValueKind == JsonValueKind.String && Methods.TryGetValue(method.GetString()!, out var keys) &&
            msg.TryGetProperty("params", out var args) && args.ValueKind == JsonValueKind.Object &&
            args.EnumerateObject().All(p => Array.IndexOf(keys, p.Name) >= 0);
    }
}
