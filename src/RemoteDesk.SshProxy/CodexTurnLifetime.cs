using System.Text.Json;

namespace RemoteDesk;

// Only legacy stdio needs the desktop SSH process to outlive its browser.
// Track our own turn/start, never an unrelated turn observed in the IDE.
internal sealed class CodexTurnLifetime
{
    private readonly object sync = new();
    private readonly MemoryStream line = new();
    private bool protectedRemote, skip;
    private string? thread, turn;
    private long? request;
    private readonly HashSet<string> completed = new();

    internal void Sending(JsonElement msg)
    {
        if (!msg.TryGetProperty("method", out var method) || !method.ValueEquals("turn/start") ||
            !msg.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long seq) ||
            !msg.GetProperty("params").TryGetProperty("threadId", out var t) || t.ValueKind != JsonValueKind.String) return;
        lock (sync)
        {
            if (protectedRemote || thread != null) return;
            thread = t.GetString();
            request = seq;
        }
    }

    internal bool KeepAlive(TimeSpan detached)
    {
        lock (sync)
            return thread != null && detached < (turn == null ? TimeSpan.FromSeconds(15) : TimeSpan.FromHours(6));
    }

    // Single reader. Only buffer small control lines. Large images/deltas
    // must keep flowing even after the browser has gone away.
    internal void Read(ReadOnlySpan<byte> bytes)
    {
        if (protectedRemote) return;
        while (!bytes.IsEmpty)
        {
            int end = bytes.IndexOf((byte)'\n');
            var part = end < 0 ? bytes : bytes[..end];
            if (line.Length + part.Length > 256 * 1024) skip = true;
            if (!skip) line.Write(part);
            if (end < 0) break;
            if (!skip) Observe(line.GetBuffer().AsMemory(0, (int)line.Length));
            line.SetLength(0);
            skip = false;
            bytes = bytes[(end + 1)..];
        }
    }

    private void Observe(ReadOnlyMemory<byte> data)
    {
        lock (sync)
        {
            if (data.Span.SequenceEqual("RD-CODEX-STDIO/2\r"u8)) { protectedRemote = true; return; }
            if (thread == null) return;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var msg = doc.RootElement;
                if (msg.ValueKind != JsonValueKind.Object) return;
                if (msg.TryGetProperty("method", out var method))
                {
                    if (method.ValueKind != JsonValueKind.String ||
                        !msg.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object ||
                        !p.TryGetProperty("threadId", out var t) || t.ValueKind != JsonValueKind.String || !t.ValueEquals(thread) ||
                        !p.TryGetProperty("turn", out var value) || value.ValueKind != JsonValueKind.Object ||
                        !value.TryGetProperty("id", out var key) || key.ValueKind != JsonValueKind.String) return;
                    if (method.ValueEquals("turn/started") && !completed.Contains(key.GetString()!)) turn ??= key.GetString();
                    if (method.ValueEquals("turn/completed"))
                    {
                        if (turn != null && key.ValueEquals(turn)) End();
                        else if (request.HasValue && completed.Count < 64) completed.Add(key.GetString()!);
                    }
                }
                else if (request.HasValue && msg.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                    id.TryGetInt64(out var seq) && seq == request)
                {
                    request = null;
                    if (msg.TryGetProperty("error", out _)) { End(); return; }
                    if (!msg.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
                        !result.TryGetProperty("turn", out var value) || value.ValueKind != JsonValueKind.Object ||
                        !value.TryGetProperty("id", out var key) || key.ValueKind != JsonValueKind.String) return;
                    if (completed.Contains(key.GetString()!) || (value.TryGetProperty("status", out var status) &&
                        status.ValueKind == JsonValueKind.String && status.GetString() is "completed" or "failed" or "interrupted")) End();
                    else turn = key.GetString();
                }
            }
            catch (JsonException) { /* Not a control line. */ }
        }
    }

    private void End() { thread = turn = null; request = null; completed.Clear(); }
}
