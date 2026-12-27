using System.Text.Json;

namespace RemoteDesk;

internal static class CodexRequest
{
    internal static bool Allowed(JsonElement msg, long bytes, IReadOnlyDictionary<string, string[]> methods)
    {
        try
        {
            if (msg.ValueKind != JsonValueKind.Object || !UniqueNames(msg)) return false;
            if (!msg.TryGetProperty("method", out var method))
                return bytes <= CodexUpload.MaxControl && msg.TryGetProperty("id", out _) && (msg.TryGetProperty("result", out _) ^ msg.TryGetProperty("error", out _));
            if (method.ValueKind != JsonValueKind.String || method.GetString() is not string name ||
                !methods.TryGetValue(name, out var keys) || !msg.TryGetProperty("params", out var args) ||
                args.ValueKind != JsonValueKind.Object ||
                args.EnumerateObject().Any(p => Array.IndexOf(keys, p.Name) < 0)) return false;
            if (name == "turn/start") return CodexUpload.Allowed(args, bytes);
            return bytes <= CodexUpload.MaxControl && (!name.StartsWith("account/", StringComparison.Ordinal) ||
                AllowedQuotaRequest(msg, method, args));
        }
        // JsonDocument defers decoding to GetString/Name. An incomplete
        // surrogate pair in an opaque identifier must fail before forwarding.
        catch (InvalidOperationException) { return false; }
    }

    private static bool UniqueNames(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) return false;
        return true;
    }

    private static bool AllowedQuotaRequest(JsonElement msg, JsonElement method, JsonElement args)
    {
        if (msg.EnumerateObject().Count() != 3 || !msg.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long number) ||
            number is <= 0 or > 9007199254740991 || !UniqueNames(args)) return false;
        if (method.ValueEquals("account/rateLimits/read")) return true;
        if (!args.TryGetProperty("idempotencyKey", out var key) || key.ValueKind != JsonValueKind.String ||
            key.GetString() is not { Length: 36 } text || !Guid.TryParseExact(text, "D", out var parsed) ||
            !text.Equals(parsed.ToString("D"), StringComparison.OrdinalIgnoreCase) || text[14] != '4' ||
            !"89aAbB".Contains(text[19])) return false;
        if (!args.TryGetProperty("creditId", out var credit)) return true;
        return credit.ValueKind == JsonValueKind.String && credit.GetString() is { Length: > 0 and <= 512 } value &&
            !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
    }
}
