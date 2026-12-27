using System.Text.Json;

namespace RemoteDesk;

internal static class CodexUpload
{
    internal const int MaxControl = 256 * 1024;
    internal const int MaxTurn = 2 * 1024 * 1024;
    private const int MaxImageUrl = 448 * 1024;

    // Keep the larger request budget exclusive to attached raster data.
    // Do not forward server-side paths, file IDs, or arbitrary URLs.
    internal static bool Allowed(JsonElement args, long bytes)
    {
        if (bytes > MaxTurn || !args.TryGetProperty("input", out var input) ||
            input.ValueKind != JsonValueKind.Array || input.GetArrayLength() > 5) return false;
        int pictures = 0, text = 0;
        foreach (var part in input.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String) return false;
            if (type.ValueEquals("text"))
            {
                if (++text > 1 || !part.TryGetProperty("text", out var message) ||
                    message.ValueKind != JsonValueKind.String || message.GetString()!.Length > 32000 ||
                    part.EnumerateObject().Any(p => p.Name is not ("text" or "type" or "text_elements")) ||
                    (part.TryGetProperty("text_elements", out var spans) &&
                     (spans.ValueKind != JsonValueKind.Array || spans.GetArrayLength() != 0))) return false;
                continue;
            }
            if (++pictures > 4 || !type.ValueEquals("image") || part.EnumerateObject().Count() != 2 ||
                !part.TryGetProperty("url", out var data) || data.ValueKind != JsonValueKind.String) return false;
            var url = data.GetString()!;
            if (url.Length > MaxImageUrl) return false;
            bool png = url.StartsWith("data:image/png;base64,", StringComparison.Ordinal);
            if (!png && !url.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)) return false;
            var payload = url.AsSpan(url.IndexOf(',') + 1);
            if (payload.Length % 4 != 0 || payload.ContainsAny(" \n\r\t")) return false;
            var buffer = new byte[payload.Length / 4 * 3];
            if (!Convert.TryFromBase64Chars(payload, buffer, out var length)) return false;
            ReadOnlySpan<byte> signature = png ? [137, 80, 78, 71, 13, 10, 26, 10] : [255, 216, 255];
            if (!buffer.AsSpan(0, length).StartsWith(signature)) return false;
            bytes -= url.Length;
        }
        return bytes <= MaxControl;
    }
}
