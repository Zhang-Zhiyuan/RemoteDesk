using System.Buffers.Binary;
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
    private const int MaxRequest = 256 * 1024;
    private const string UnknownSystemCommand = "codex -c thread_unload_delay_secs=1 app-server";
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

    // Keep the UTF-16 encoded command below the Windows SSH shell's command-line limit.
    private static string WindowsCommand()
    {
        var script = string.Join('\n', Encoding.UTF8.GetString(Asset("launch-windows.ps1"))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(line => !line.StartsWith('#')));
        return "powershell.exe -NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    internal static string RemoteCommand(string system) => system switch
    {
        "windows" => WindowsCommand(),
        "linux" => "sh -c '" + Encoding.UTF8.GetString(Asset("launch-linux.sh")).Replace("\r\n", "\n").Replace("'", "'\\''") + "'",
        "auto" => UnknownSystemCommand,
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
        else if (args is ["--codex-paired", var directId, _] &&
            Guid.TryParseExact(directId, "N", out var paired) && paired != Guid.Empty)
        {
            label = DirectSshTarget.PairedAlias(paired);
            route = ["-F", SshCommandProfiles.ManagedConfigPath, "--", label];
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
        string key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        byte[] bearer = Encoding.ASCII.GetBytes("Bearer " + token);
        string authority = "", origin = "", reason = "远端 Codex 已退出。请确认目标系统账号已安装 Codex 并已登录。";
        var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait });
        long lastSeen = Environment.TickCount64;
        int opened = 0;
        var turns = new CodexTurnLifetime();
        var detached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stdio = start.ArgumentList.LastOrDefault() == UnknownSystemCommand;
        bool knownStdio = stdio;
        if (knownStdio) frames.Writer.TryWrite("RD-CODEX-STDIO/1\r\n"u8.ToArray());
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
                    "/app.js" => ("app.js", "application/javascript"), "/wire.js" => ("wire.js", "application/javascript"),
                    "/images.js" => ("images.js", "application/javascript"),
                    "/markdown-it.min.js" => ("markdown-it.min.js", "application/javascript"),
                    "/prism.min.js" => ("prism.min.js", "application/javascript"),
                    "/syntax-worker.js" => ("syntax-worker.js", "application/javascript"),
                    "/markdown.js" => ("markdown.js", "application/javascript"), _ => default };
                if (asset.Item1 == null) { res.StatusCode = 404; return; }
                res.ContentType = asset.Item2 + "; charset=utf-8";
                await res.Body.WriteAsync(Asset(asset.Item1), context.RequestAborted);
                return;
            }
            if (!HttpMethods.IsPost(req.Method) || req.Headers.Origin != origin ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(req.Headers.Authorization.ToString()), bearer))
            { res.StatusCode = 403; return; }
            if (!req.HasJsonContentType()) { res.StatusCode = 415; return; }
            if (detached.Task.IsCompleted) { res.StatusCode = 410; return; }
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
                    await JsonSerializer.SerializeAsync(res.Body, new { label, accept }, cancellationToken: ct);
                    return;
                }
                if (Volatile.Read(ref opened) == 0) { res.StatusCode = 409; return; }
                if (path == "/api/events")
                {
                    // A killed browser cannot run pagehide. This event stream
                    // has a single reader and cannot recover a lost batch.
                    using var aborted = context.RequestAborted.Register(() => detached.TrySetResult());
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    poll.CancelAfter(TimeSpan.FromSeconds(15));
                    try { await frames.Reader.WaitToReadAsync(poll.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    using var packet = new MemoryStream();
                    using (var json = new Utf8JsonWriter(packet))
                    {
                        json.WriteStartObject(); json.WriteStartArray("wire");
                        int bytes = 0;
                        while (bytes < MaxRequest && frames.Reader.TryRead(out var frame))
                        { json.WriteBase64StringValue(frame); bytes += frame.Length; }
                        json.WriteEndArray(); json.WriteBoolean("closed", frames.Reader.Completion.IsCompleted);
                        json.WriteString("error", reason); json.WriteEndObject();
                    }
                    await res.Body.WriteAsync(packet.GetBuffer().AsMemory(0, (int)packet.Length), ct);
                    return;
                }
                if (path == "/api/close")
                {
                    try { await res.WriteAsync("{}", ct); }
                    finally { detached.TrySetResult(); }
                    return;
                }
                var msg = incoming.RootElement;
                byte[] outgoing;
                if (path == "/api/send" && Allowed(msg))
                    outgoing = Volatile.Read(ref stdio) ? [.. JsonSerializer.SerializeToUtf8Bytes(msg), (byte)'\n']
                        : ClientFrame(1, Encoding.UTF8.GetBytes(msg.GetRawText()));
                else if (path == "/api/pong" && !Volatile.Read(ref stdio) && msg.ValueKind == JsonValueKind.String &&
                         msg.TryGetBytesFromBase64(out var pong) && pong.Length <= 125)
                    outgoing = ClientFrame(10, pong);
                else { res.StatusCode = path is "/api/send" or "/api/pong" ? 400 : 404; return; }
                await writer.WaitAsync(ct);
                try
                {
                    if (detached.Task.IsCompleted) { res.StatusCode = 410; return; }
                    if (Volatile.Read(ref stdio)) turns.Sending(msg);
                    await ssh.StandardInput.BaseStream.WriteAsync(outgoing, lifetime.Token);
                    await ssh.StandardInput.BaseStream.FlushAsync(lifetime.Token);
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
                byte[] buffer = new byte[32768];
                bool first = !knownStdio;
                int count;
                while ((count = await source.ReadAsync(buffer, lifetime.Token)) != 0)
                {
                    if (first) { Volatile.Write(ref stdio, buffer[0] == 'R'); first = false; }
                    if (stdio) turns.Read(buffer.AsSpan(0, count));
                    if (detached.Task.IsCompleted) continue;
                    var chunk = buffer[..count];
                    if (frames.Writer.TryWrite(chunk)) continue;
                    // Backpressure protects memory while a browser is slow.
                    // Bound it if the browser vanished between event polls.
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    wait.CancelAfter(TimeSpan.FromSeconds(15));
                    try { await frames.Writer.WriteAsync(chunk, wait.Token); }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested)
                    { detached.TrySetResult(); }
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
            var handshake = Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n");
            try
            {
                if (!knownStdio)
                {
                    await ssh.StandardInput.BaseStream.WriteAsync(handshake, lifetime.Token);
                    await ssh.StandardInput.BaseStream.FlushAsync(lifetime.Token);
                }
            }
            catch (IOException) { /* ReadFrames reports the SSH exit reason to the panel. */ }
            Console.Error.WriteLine("Codex 会话已打开。首次连接时，请在此窗口核对 SSH 主机指纹或登录。");
            open(origin + "/#" + token);
            while (!lifetime.IsCancellationRequested && !detached.Task.IsCompleted)
            {
                long idle = Environment.TickCount64 - Interlocked.Read(ref lastSeen);
                if (idle > 180000 || (reader.IsCompleted && Volatile.Read(ref opened) != 0 && idle > 3000)) break;
                await Task.WhenAny(detached.Task, Task.Delay(500, lifetime.Token));
            }
            detached.TrySetResult();
            // A vanished tab can strand the reader on a full channel.
            while (frames.Reader.TryRead(out _)) { }
            var elapsed = Stopwatch.StartNew();
            if (!reader.IsCompleted && turns.KeepAlive(elapsed.Elapsed))
            {
                Console.Error.WriteLine("面板已关闭，正在等待远端 Codex 结束本轮任务。请保留此窗口。");
                while (!reader.IsCompleted && turns.KeepAlive(elapsed.Elapsed))
                    await Task.Delay(250, lifetime.Token);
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
        78 => "远端 Codex 后台服务未就绪。请在目标账号的普通终端运行 codex app-server daemon start，并确认该版本支持 app-server proxy。",
        255 => "SSH 未能登录。中继连接请在「终端选项 · 登录修复」中选择 Windows 配对或 Linux / WSL 免密登录。直连请核对系统、账号和端口。",
        _ => "远端 Codex 已退出。请确认目标系统账号已安装 Codex 并已登录。"
    };

    private static byte[] ClientFrame(byte opcode, byte[] payload)
    {
        int lengthBytes = payload.Length < 126 ? 0 : payload.Length <= ushort.MaxValue ? 2 : 8;
        int maskOffset = 2 + lengthBytes;
        var frame = new byte[maskOffset + 4 + payload.Length];
        frame[0] = (byte)(0x80 | opcode);
        frame[1] = (byte)(0x80 | (lengthBytes == 0 ? payload.Length : lengthBytes == 2 ? 126 : 127));
        if (lengthBytes == 2) BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)payload.Length);
        if (lengthBytes == 8) BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2), (ulong)payload.Length);
        RandomNumberGenerator.Fill(frame.AsSpan(maskOffset, 4));
        for (int i = 0; i < payload.Length; i++)
            frame[maskOffset + 4 + i] = (byte)(payload[i] ^ frame[maskOffset + i % 4]);
        return frame;
    }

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
