using System.Text.Json;

namespace RemoteDesk;

internal readonly record struct RelayDeploymentHealth(bool Busy, string Source, string Activity)
{
    public static RelayDeploymentHealth Parse(JsonElement response)
    {
        RelayTls.EnsureSuccess(response);
        if (!response.TryGetProperty("busy", out var busy) ||
            busy.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !response.TryGetProperty("serverSourceSha256", out var hash) ||
            hash.ValueKind != JsonValueKind.String || hash.GetString() is not { Length: 64 } source ||
            !source.All(char.IsAsciiHexDigit))
            throw new RelayProtocolException("无法确认中继状态，请在空闲时手动更新。");

        List<string> activity = [];
        if (response.TryGetProperty("activity", out var counts) && counts.ValueKind == JsonValueKind.Object)
        {
            void Add(string name, string text)
            {
                if (counts.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out int n) && n > 0) activity.Add($"{text} {n}");
            }
            Add("desktop", "桌面");
            Add("ssh", "SSH");
            Add("pairing", "配对");
            Add("downloads", "下载");
        }
        return new(busy.GetBoolean() || activity.Count != 0, source, string.Join(" · ", activity));
    }

    public static async Task<RelayDeploymentHealth> ReadAsync(RelayConnectionOptions options, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var (client, stream) = await RelayTls.ConnectAsync(options, timeout.Token).ConfigureAwait(false);
            using (client)
            using (stream)
            {
                await RelayTls.WriteJsonAsync(stream, new { version = 1, role = "health", token = options.AccessToken },
                    timeout.Token).ConfigureAwait(false);
                using var response = await RelayTls.ReadJsonAsync(stream, timeout.Token).ConfigureAwait(false);
                return Parse(response.RootElement);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("检查中继状态超时，已停止等待。");
        }
    }
}

// One deadline across all retries, including a new viewer arriving in the gap
// between a health response and the installer's exclusive lock.
internal sealed class RelayDeploymentWait(TimeProvider clock, Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
{
    internal static readonly TimeSpan Limit = TimeSpan.FromHours(2);
    private long? _start;
    private string? _source;

    public async Task WaitAsync(
        Func<CancellationToken, Task<RelayDeploymentHealth>> read,
        Func<bool> locallyBusy, Action<string> report, CancellationToken token)
    {
        _start ??= clock.GetTimestamp();
        TimeSpan Remaining() => Limit - clock.GetElapsedTime(_start.Value);
        bool idle = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Remaining() <= TimeSpan.Zero) throw new TimeoutException("等待已达 2 小时，未执行升级。");
            RelayDeploymentHealth health = await read(token);
            token.ThrowIfCancellationRequested();
            _source ??= health.Source;
            if (!StringComparer.OrdinalIgnoreCase.Equals(_source, health.Source))
                throw new InvalidOperationException("等待期间中继版本已变更，请重新核对后部署。");
            TimeSpan remaining = Remaining();
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("等待已达 2 小时，未执行升级。");
            bool available = !health.Busy && !locallyBusy();
            if (idle && available) return;
            idle = available;
            string reason = idle ? "正在确认中继空闲" :
                health.Activity.Length > 0 ? "等待中继空闲 · " + health.Activity :
                health.Busy ? "等待中继空闲" : "等待本机连接结束";
            report($"{reason} · 最多再等 {Math.Ceiling(remaining.TotalMinutes)} 分钟");
            TimeSpan delay = TimeSpan.FromSeconds(idle ? 3 : 15);
            delay = remaining < delay ? remaining : delay;
            await (delayAsync?.Invoke(delay, token) ?? Task.Delay(delay, clock, token));
        }
    }
}
