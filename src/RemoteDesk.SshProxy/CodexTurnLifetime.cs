using System.Text.Json;

namespace RemoteDesk;

// Only legacy stdio needs the desktop SSH process to outlive its browser.
// Track our own turn/start, never an unrelated turn observed in the IDE.
internal sealed class CodexTurnLifetime
{
    private readonly object sync = new();
    private readonly MemoryStream line = new();
    private bool protectedRemote, skip;
    private sealed class Submission(string thread)
    {
        internal readonly string Thread = thread;
        internal string? Turn;
        internal bool Pending = true;
        internal readonly HashSet<string> Completed = new();
    }
    private readonly Dictionary<long, Submission> submissions = new();

    internal void Sending(JsonElement msg)
    {
        if (!msg.TryGetProperty("method", out var method) || !method.ValueEquals("turn/start") ||
            !msg.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long seq) ||
            !msg.GetProperty("params").TryGetProperty("threadId", out var t) || t.ValueKind != JsonValueKind.String) return;
        lock (sync)
        {
            if (!protectedRemote && t.GetString() is { Length: > 0 } thread)
                submissions.TryAdd(seq, new Submission(thread));
        }
    }

    internal bool KeepAlive(TimeSpan detached)
    {
        lock (sync)
            return submissions.Values.Any(s => detached < (s.Turn == null ? TimeSpan.FromSeconds(15) : TimeSpan.FromHours(6)));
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
            if (data.Span.SequenceEqual("RD-CODEX-STDIO/2\r"u8)) { protectedRemote = true; submissions.Clear(); return; }
            if (submissions.Count == 0) return;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var msg = doc.RootElement;
                if (msg.ValueKind != JsonValueKind.Object) return;
                if (msg.TryGetProperty("method", out var method))
                {
                    if (method.ValueKind != JsonValueKind.String ||
                        !msg.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object ||
                        !p.TryGetProperty("threadId", out var t) || t.ValueKind != JsonValueKind.String ||
                        !p.TryGetProperty("turn", out var value) || value.ValueKind != JsonValueKind.Object ||
                        !value.TryGetProperty("id", out var key) || key.ValueKind != JsonValueKind.String) return;
                    if (!method.ValueEquals("turn/started") && !method.ValueEquals("turn/completed")) return;
                    foreach (var (seq, state) in submissions)
                    {
                        if (!t.ValueEquals(state.Thread)) continue;
                        if (method.ValueEquals("turn/started"))
                        {
                            if (!state.Completed.Contains(key.GetString()!)) state.Turn ??= key.GetString();
                        }
                        else if (state.Pending)
                        {
                            // A notification identifies the thread, not our RPC.
                            // A previous turn can start and finish before our reply.
                            if (key.ValueEquals(state.Turn)) state.Turn = null;
                            if (state.Completed.Count < 64) state.Completed.Add(key.GetString()!);
                        }
                        else if (key.ValueEquals(state.Turn)) submissions.Remove(seq);
                    }
                }
                else if (msg.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number &&
                    id.TryGetInt64(out var seq) && submissions.TryGetValue(seq, out var state) && state.Pending)
                {
                    state.Pending = false;
                    if (msg.TryGetProperty("error", out _)) { submissions.Remove(seq); return; }
                    if (!msg.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
                        !result.TryGetProperty("turn", out var value) || value.ValueKind != JsonValueKind.Object ||
                        !value.TryGetProperty("id", out var key) || key.ValueKind != JsonValueKind.String) return;
                    if (state.Completed.Contains(key.GetString()!) || (value.TryGetProperty("status", out var status) &&
                        status.ValueKind == JsonValueKind.String && status.GetString() is "completed" or "failed" or "interrupted")) submissions.Remove(seq);
                    else state.Turn = key.GetString();
                }
            }
            catch (JsonException) { /* Not a control line. */ }
        }
    }

}
