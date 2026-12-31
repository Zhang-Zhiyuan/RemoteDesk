using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class CodexImagePreviewTests
{
    private const string Image = "/work/截图.png";
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    [Theory]
    [InlineData(Image, Image)]
    [InlineData(@"c:\Users\Test\.codex\generated_images\turn\结果 1.PNG", "/C:/Users/Test/.codex/generated_images/turn/结果 1.PNG")]
    [InlineData("/D:/dev/project/1.gif", "/D:/dev/project/1.gif")]
    [InlineData("D:/1.jpeg", "/D:/1.jpeg")]
    [InlineData("/图/文件 💡.WebP", "/图/文件 💡.WebP")]
    public void NormalizesOnlyTheConfirmedSftpPath(string raw, string expected)
    {
        Assert.Equal(expected, CodexImagePreview.RequestedPath(JsonSerializer.SerializeToElement(new { path = raw })));
        Assert.Equal(expected, CodexImagePreview.Normalize(expected));
    }

    [Fact]
    public void RejectsAmbiguousHiddenAndSpecialPaths()
    {
        foreach (var raw in new string?[] { null, "", "pic.png", "~/p.jpg", "https://host/p.png", "file:///tmp/p.png",
            "//server/p.png", @"\\server\share\p.png", @"\\?\C:\p.png", @"\\.\pipe\p.png", "C:p.png",
            "C:/p.txt:p.png", "/x/C:/p.png", "C:/NUL.png", "C:/com1.jpg", "C:/lpt².jpg", "C:/prn /p.png",
            "C:/PROGRA~1/p.png", "C:/Windows/p.png", "D:/ProgramData/p.png", "/dev/zero.png", "/proc/self/fd/3.png",
            "/etc/p.png", "/home/u/.ssh/p.png", "/u/.codex/auth.png", "/u/.git/p.png", "/tmp/*.png", "/tmp/p?.jpg",
            "/tmp/[x].png", "/tmp/{a,b}.png", "/tmp/p.jpg#x.png", "/tmp/../p.png", @"C:\..\p.png", "/a//p.png",
            "/a/./p.png", @"/a\p.png", "/a./p.png", "/a /p.png", "/tmp/%2e%2e/p.png", "/tmp/\u202ep.png",
            "/p\0.png", "/p\n.png", "/p\u007f.png", "/p\u2029.png", "/p\ud800.png", "/tmp/p.png ", "/tmp/p.png/",
            "/p.svg", "/p.png.txt", "/p.avif", "/" + new string('x', 256) + ".png", new string('/', 2048) + "p.png",
            string.Concat(Enumerable.Repeat("/a", 49)) + "/p.png" })
            Assert.Null(CodexImagePreview.Normalize(raw));
        foreach (var raw in new[] { "null", "{}", "[]", """{"path":22}""", """{"path":"/a.png","other":"x"}""",
            """{"path":"/a.png","path":"/b.png"}""", """{"path":"/tmp/p\ud800.png"}""" })
        {
            using var doc = JsonDocument.Parse(raw);
            Assert.Null(CodexImagePreview.RequestedPath(doc.RootElement));
        }
    }

    [Fact]
    public void UsesOnlyTheExistingOpenSshRouteInStrictBatchMode()
    {
        var session = new ProcessStartInfo(SshTerminalLauncher.ExecutablePath);
        foreach (var arg in new[] { "-T", "-F", @"C:\Test Dir\config", "--", "rd-host", "codex app-server" })
            session.ArgumentList.Add(arg);
        var start = CodexImagePreview.SftpStart(session)!;
        Assert.Equal(SshTerminalLauncher.ExecutablePath, start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.Equal("-s", start.ArgumentList.First());
        Assert.Contains("-oBatchMode=yes", start.ArgumentList);
        Assert.Contains("-oStrictHostKeyChecking=yes", start.ArgumentList);
        Assert.Equal(new[] { "-T", "-F", @"C:\Test Dir\config", "--", "rd-host", "sftp" }, start.ArgumentList.TakeLast(6));
        Assert.Equal("codex app-server", session.ArgumentList.Last());
        session.FileName = "not-ssh";
        Assert.Null(CodexImagePreview.SftpStart(session));
    }

    [Fact]
    public async Task InvalidOrUnconfirmedSpellingDoesNotStartAProcess()
    {
        var neverStart = new ProcessStartInfo();
        foreach (string raw in new[] { "pic.png", "/tmp/*.png", @"C:\pic.png", "/c:/pic.png", "/tmp/../pic.png" })
            await Assert.ThrowsAsync<CodexImagePreview.Rejected>(() =>
                CodexImagePreview.ReadAsync(neverStart, raw, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CodexImagePreview.ReadAsync(neverStart, Image, new CancellationToken(true)));
    }

    [Fact]
    public async Task CancellationClosesStalledSubsystemPipes()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            Arguments = "-NonInteractive -NoProfile -Command Start-Sleep -Seconds 15",
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        using var stop = new CancellationTokenSource();
        var pending = CodexImagePreview.ReadAsync(start, Image, stop.Token);
        stop.CancelAfter(150);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("jpeg", "\u00ff\u00d8\u00ff", "jpeg")]
    [InlineData("JPG", "\u00ff\u00d8\u00ff", "jpeg")]
    [InlineData("gif", "GIF87a", "gif")]
    [InlineData("GIF", "GIF89a", "gif")]
    [InlineData("WebP", "RIFF....WEBPVP8 ", "webp")]
    [InlineData("webp", "RIFF....WEBPVP8L", "webp")]
    [InlineData("webp", "RIFF....WEBPVP8X", "webp")]
    public void RequiresMatchingRasterSignatures(string suffix, string header, string mime)
    {
        var bytes = Encoding.Latin1.GetBytes(header.PadRight(32));
        Assert.Equal("image/" + mime, CodexImagePreview.MimeType("/pic." + suffix, bytes));
        Assert.Throws<CodexImagePreview.Rejected>(() => CodexImagePreview.MimeType("/pic." + suffix, Png));
        Assert.Throws<CodexImagePreview.Rejected>(() => CodexImagePreview.MimeType(Image, bytes));
    }

    // Synthetic SFTP v3 replies exercise the wire parser without an SSH service.
    private static byte[] U32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
    private static byte[] Bytes(byte[] value) => [.. U32(value.Length), .. value];
    private static byte[] Packet(byte type, int id, byte[] data) => Bytes([type, .. U32(id), .. data]);
    private static byte[] Attrs(int id, int mode = 0x8000, int? size = null, int mtime = 2) =>
        Packet(105, id, [.. U32(13), .. U32(0), .. U32(size ?? Png.Length), .. U32(mode), .. U32(0), .. U32(mtime)]);
    private static byte[] Name(int id, string path = Image) =>
        Packet(104, id, [.. U32(1), .. Bytes(Encoding.UTF8.GetBytes(path)), .. Bytes([]), .. U32(0)]);
    private static readonly byte[] Hello = Packet(2, 3, []);
    private static readonly byte[] Open = Packet(102, 4, Bytes([99]));
    private static readonly byte[] Ready = [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2), .. Name(3), .. Open, .. Attrs(5)];
    private static readonly byte[] Downloaded = [.. Ready, .. Packet(103, 6, Bytes(Png)), .. Packet(101, 7, U32(1)),
        .. Packet(101, 8, U32(0)), .. Attrs(9, 0x4000)];

    private static Task<(byte[] Data, string Mime)> Read(byte[] script, MemoryStream? sent = null) =>
        new CodexImagePreview.Sftp(new MemoryStream(script), sent ?? new MemoryStream(), CancellationToken.None).FetchAsync(Image);

    [Fact]
    public async Task ChecksEveryParentAndRejectsChangesBeforeAndAfterOpen()
    {
        foreach (var invalid in new byte[][] {
            [.. Hello, .. Attrs(1, 0xa000)],
            [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2, 0xa000)],
            [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2, 0x1000)],
            [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2, size: 1)],
            [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2, size: 8 * 1024 * 1024 + 1)],
            [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2), .. Name(3, "/private.png")],
            [.. Hello, .. Attrs(1, 0x4000), .. Attrs(2), .. Name(3), .. Open, .. Attrs(5, mtime: 99)],
            [.. Downloaded, .. Attrs(10, size: 998), .. Name(11)],
            [.. Downloaded, .. Attrs(10), .. Name(11, "/private.png")] })
            await Assert.ThrowsAsync<CodexImagePreview.Rejected>(() => Read(invalid));

        using var requests = new MemoryStream();
        var ok = await Read([.. Downloaded, .. Attrs(10), .. Name(11)], requests);
        Assert.Equal("image/png", ok.Mime);
        Assert.Equal(Png, ok.Data);
        var sent = requests.ToArray();
        int pos = 0;
        foreach (var type in new[] { 1, 7, 7, 16, 3, 8, 5, 5, 4, 7, 7, 16 })
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(sent.AsSpan(pos));
            Assert.Equal(type, sent[pos + 4]);
            if (type == 3) Assert.Equal(Encoding.UTF8.GetBytes(Image), sent.AsSpan(pos + 13, length - 17).ToArray());
            pos += length + 4;
        }
        Assert.Equal(sent.Length, pos);
    }

    [Fact]
    public async Task RejectsBadLengthsResponseIdsAndServerDiagnostics()
    {
        foreach (var invalid in new byte[][] { U32(-1), U32(4), U32(65537), Packet(2, 4, []),
            [.. Hello, .. Attrs(7, 0x4000)], [.. Hello, .. Packet(105, 1, [])],
            [.. Ready, .. Packet(103, 6, Bytes([]))], [.. Ready, .. Packet(103, 6, Bytes([.. Png, 0]))],
            [.. Ready, .. Packet(103, 6, U32(-1))], [.. Ready, .. Packet(103, 12, Bytes(Png))],
            [.. Ready, .. Packet(101, 6, [.. U32(3), .. Bytes("private-path"u8.ToArray())])] })
        {
            var ex = await Assert.ThrowsAnyAsync<IOException>(() => Read(invalid));
            Assert.DoesNotContain("private-path", ex.Message);
        }
    }

    [Fact]
    public async Task AcceptsShortReadsAndOutOfOrderBlocks()
    {
        var bytes = new byte[70000];
        new Random(1234).NextBytes(bytes);
        Png.CopyTo(bytes, 0);
        var ok = await Read([.. Hello, .. Attrs(1, 0x4000), .. Attrs(2, size: bytes.Length), .. Name(3),
            .. Open, .. Attrs(5, size: bytes.Length), .. Packet(103, 6, Bytes(bytes[..8])),
            .. Packet(103, 7, Bytes(bytes[8..32768])), .. Packet(103, 9, Bytes(bytes[65536..])),
            .. Packet(103, 8, Bytes(bytes[32768..65536])), .. Packet(101, 10, U32(1)), .. Packet(101, 11, U32(0)),
            .. Attrs(12, 0x4000), .. Attrs(13, size: bytes.Length), .. Name(14)]);
        Assert.Equal(bytes, ok.Data);
    }

    // Each time the client waits for another reply after a write, a relay
    // must cover one network round trip. Count these without wall-clock sleeps.
    private sealed class Trips(byte[] replies, MemoryStream requests) : MemoryStream(replies)
    {
        private long last;
        public int Count { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (requests.Length != last)
            {
                last = requests.Length;
                ++Count;
            }
            return base.ReadAsync(buffer, token);
        }
    }

    [Fact]
    public async Task DeepWindowsPathPipelinesOnlyRechecksAndRejectsAChangedParent()
    {
        const int depth = 40;
        string path = "/C:/" + string.Concat(Enumerable.Repeat("folder/", depth)) + "结果 1.png";
        async Task<int> ReadPath(bool changed)
        {
            var script = new List<byte>(Hello);
            int id = 0;
            for (int i = 0; i < depth; ++i) script.AddRange(Attrs(++id, 0x4000));
            script.AddRange(Attrs(++id));
            script.AddRange(Name(++id, path));
            script.AddRange(Packet(102, ++id, Bytes([99])));
            script.AddRange(Attrs(++id));
            script.AddRange(Packet(103, ++id, Bytes(Png)));
            script.AddRange(Packet(101, ++id, U32(1)));
            script.AddRange(Packet(101, ++id, U32(0)));
            // Reverse each batch, including the batch containing the file.
            foreach (var group in Enumerable.Range(0, depth + 1).Chunk(16))
            {
                foreach (int i in group.Reverse())
                    script.AddRange(Attrs(id + i + 1, i == depth ? 0x8000 : changed && i == 1 ? 0xa000 : 0x4000));
            }
            script.AddRange(Name(id + depth + 2, path));
            using var sent = new MemoryStream();
            using var replies = new Trips(script.ToArray(), sent);
            var result = await new CodexImagePreview.Sftp(replies, sent, CancellationToken.None).FetchAsync(path);
            Assert.Equal(Png, result.Data);
            return replies.Count;
        }
        Assert.Equal(52, await ReadPath(false)); // 90 serial trips would exceed 30 s at 350 ms RTT.
        await Assert.ThrowsAsync<CodexImagePreview.Rejected>(() => ReadPath(true));
    }
}
