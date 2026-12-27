using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class CodexUploadTests
{
    private const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
    private static bool Accept(params object[] parts)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new { input = parts });
        using var doc = JsonDocument.Parse(data);
        return CodexUpload.Allowed(doc.RootElement, data.Length);
    }

    [Fact]
    public void AllowsFourInlineImagesAndTextWithoutRaisingTheTextLimit()
    {
        var image = new { type = "image", url = Png };
        var large = new { type = "image", url = "data:image/jpeg;base64,/9j/" + new string('A', 384 * 1024) };
        Assert.True(Accept(image));
        Assert.True(Accept(new { type = "text", text = "中文", text_elements = Array.Empty<int>() }, image, large, large, large));
        Assert.False(Accept(image, image, image, image, image));
        Assert.False(Accept(new { type = "text", text = new string('a', 32001) }, image));
        Assert.False(Accept(new { type = "image", url = large.url + new string('A', 64 * 1024) }));
    }

    [Fact]
    public void ForbidsServerFileReferencesAndDisguisedNonImages()
    {
        Assert.False(Accept(new { type = "localImage", path = "/etc/test" }));
        Assert.False(Accept(new { type = "image", url = Png, path = "/tmp/x" }));
        Assert.False(Accept(new { type = "image", url = "https://example.invalid/image.png" }));
        Assert.False(Accept(new { type = "image", url = "data:image/png;base64,SGVsbG8=" }));
        Assert.False(Accept(new { type = "image", url = Png + "####" }));
        Assert.False(Accept(new { type = "text", text = "x", url = Png }));
    }
}
