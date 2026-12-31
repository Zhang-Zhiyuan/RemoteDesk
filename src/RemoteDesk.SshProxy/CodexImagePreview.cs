using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RemoteDesk;

// One confirmed file, on the same OpenSSH route as the panel. The file name
// is only ever a length-prefixed SFTP string, never an argument or shell input.
internal static class CodexImagePreview
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly Regex Drive = new(@"^/?([a-zA-Z]):[/\\]", RegexOptions.CultureInvariant);
    private static readonly Regex Device = new(@"^(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *(?:\..*)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed class Rejected(string reason) : IOException(reason);

    internal static string? RequestedPath(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("path", out var path) ||
            path.ValueKind != JsonValueKind.String || message.EnumerateObject().Count() != 1) return null;
        try { return Normalize(path.GetString()); }
        catch (InvalidOperationException) { return null; } // Malformed JSON surrogate pair.
    }

    // Keep this list in step with AndroidCodexImageFile. Hidden configuration
    // trees are not images, except Codex's own generated_images directory.
    internal static string? Normalize(string? path)
    {
        if (path is not { Length: > 0 and <= 2048 }) return null;
        var drive = Drive.Match(path);
        if (!drive.Success && path[0] != '/') return null;
        var root = drive.Success ? "/" + drive.Groups[1].Value.ToUpperInvariant() + ":/" : "/";
        var rest = drive.Success ? path[drive.Length..].Replace('\\', '/') : path[1..];
        if (root.Length + rest.Length > 2048 || rest.AsSpan().IndexOfAny("\\:*?\"<>|%#[]{}") >= 0) return null;
        for (int i = 0; i < rest.Length; i++)
        {
            if (!Rune.TryGetRuneAt(rest, i, out var rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or
                UnicodeCategory.ParagraphSeparator) return null;
            i += rune.Utf16SequenceLength - 1;
        }
        var parts = rest.Split('/');
        if (parts.Length > 48 || Path.GetExtension(parts[^1]).ToLowerInvariant() is not
            (".png" or ".jpg" or ".jpeg" or ".webp" or ".gif")) return null;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length is 0 or > 255 || part.EndsWith('.') || char.IsWhiteSpace(part[0]) ||
                char.IsWhiteSpace(part[^1]) || Device.IsMatch(part) || (drive.Success && part.Contains('~'))) return null;
            if (part.StartsWith('.') && !(part == ".codex" && i + 2 < parts.Length && parts[i + 1] == "generated_images"))
                return null;
            string lower = part.ToLowerInvariant();
            if (lower is "windows" or "appdata" or "programdata" or "system volume information" or "$recycle.bin" or
                "application data" or "system32" or "syswow64") return null;
            if (!drive.Success && i == 0 && lower is "dev" or "proc" or "sys" or "etc" or "run" or "boot") return null;
        }
        return root + rest;
    }

    internal static ProcessStartInfo? SftpStart(ProcessStartInfo session)
    {
        var args = session.ArgumentList;
        if (args.Count < 3 || args[^3] != "--" ||
            !session.FileName.Equals(SshTerminalLauncher.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return null;
        var start = new ProcessStartInfo(session.FileName)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var option in new[] { "-s", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes",
            "-oPermitLocalCommand=no", "-oForwardX11=no", "-oConnectionAttempts=1", "-oConnectTimeout=10" })
            start.ArgumentList.Add(option);
        foreach (var arg in args.SkipLast(1)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("sftp");
        return start;
    }

    internal static async Task<(byte[] Data, string Mime)> ReadAsync(
        ProcessStartInfo start, string path, CancellationToken ct)
    {
        if (path == null || path != Normalize(path)) throw new Rejected("不支持此图片路径。");
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        int stopped = 0;
        void Stop()
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        }
        using var onCancel = ct.Register(Stop);
        // Do not show, retain or return remote diagnostics. They can contain paths.
        var diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            var reader = new Sftp(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, ct);
            return await reader.FetchAsync(path);
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            // Windows may surface cancellation as EOF on a closed process pipe.
            throw new OperationCanceledException(ct);
        }
        finally
        {
            Stop();
            try { await diagnostics.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException) { }
        }
    }

    internal static string MimeType(string path, ReadOnlySpan<byte> data)
    {
        if (data.Length < 16) throw new Rejected("图片内容无效。");
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" when data[0] == 137 && data[1..16].SequenceEqual("PNG\r\n\x1a\n\0\0\0\rIHDR"u8) => "image/png",
            ".jpg" or ".jpeg" when data[0] == 255 && data[1] == 216 && data[2] == 255 => "image/jpeg",
            ".gif" when data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) => "image/gif",
            ".webp" when data.StartsWith("RIFF"u8) && data[8..15].SequenceEqual("WEBPVP8"u8)
                && data[15] is 32 or 76 or 88 => "image/webp",
            _ => throw new Rejected("图片格式与扩展名不符。")
        };
    }

    // OpenSSH owns aliases, ProxyCommand, keys and host verification. Speak the
    // small read-only subset of SFTP v3 on its pipes; sftp.exe batch commands
    // cannot check lstat on each component or bound a growing download.
    internal sealed class Sftp(Stream input, Stream output, CancellationToken ct)
    {
        private const byte Init = 1, Version = 2, Open = 3, Close = 4, Read = 5, Lstat = 7, Fstat = 8,
            RealPath = 16, Status = 101, Handle = 102, Data = 103, Name = 104, Attrs = 105;
        private const int Block = 32768;
        private uint sequence;

        private sealed class Reply(byte[] packet)
        {
            private int offset = 5;
            public byte Type => packet[0];
            public uint Id => BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1));
            private ReadOnlySpan<byte> Take(int count)
            {
                if (count < 0 || count > packet.Length - offset) throw new IOException();
                offset += count;
                return packet.AsSpan(offset - count, count);
            }
            public uint Number() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
            public ulong Long() => BinaryPrimitives.ReadUInt64BigEndian(Take(8));
            public ReadOnlySpan<byte> Bytes() => Take((int)Number());
        }

        private async Task<uint> Send(byte type, byte[]? value, int offset = 0, int count = 0)
        {
            uint id = type == Init ? 3 : ++sequence;
            int end = value == null ? 9 : 13 + value.Length;
            var packet = new byte[end + (type == Read ? 12 : type == Open ? 8 : 0)];
            BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length - 4);
            packet[4] = type;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(5), id);
            if (value != null)
            {
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(9), value.Length);
                value.CopyTo(packet, 13);
            }
            if (type == Open) BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(end), 1); // SSH_FXF_READ
            if (type == Read)
            {
                BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(end), offset);
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(end + 8), count);
            }
            await output.WriteAsync(packet, ct);
            return id;
        }

        private async Task<Reply> Receive(byte type, uint? id = null)
        {
            var prefix = new byte[4];
            await input.ReadExactlyAsync(prefix, ct);
            int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
            if (size is < 5 or > 65536) throw new IOException();
            var payload = new byte[size];
            await input.ReadExactlyAsync(payload, ct);
            var reply = new Reply(payload);
            if (id.HasValue && id != reply.Id) throw new IOException();
            if (type != reply.Type)
            {
                if (reply.Type == Status && reply.Number() is 2 or 3)
                    throw new Rejected("远端图片不存在或当前账号无权读取。");
                throw new IOException();
            }
            return reply;
        }

        private static (int Size, uint Modified) Inspect(Reply attrs, bool directory = false)
        {
            uint flags = attrs.Number();
            ulong size = (flags & 1) != 0 ? attrs.Long() : 0;
            if ((flags & 2) != 0) attrs.Long(); // uid and gid
            if ((flags & 4) == 0 || (attrs.Number() & 0xf000) != (directory ? 0x4000 : 0x8000))
                throw new Rejected("不支持链接或非常规文件。");
            if (directory) return default;
            if (size < 16) throw new Rejected("图片内容无效。");
            if (size > MaxBytes) throw new Rejected("图片超过 8 MiB。");
            return ((int)size, (flags & 8) == 0 ? 0 : (uint)attrs.Long()); // atime then mtime
        }

        private async Task<(int Size, uint Modified)> InspectPath(string path, byte[] encoded, bool recheck = false)
        {
            // Before OPEN, validate each parent before descending. After CLOSE
            // all paths have been checked once and no more content can be read.
            // Pipeline only the repeated metadata checks to avoid a second full
            // round trip per directory on deep projects over a slow relay.
            int window = recheck ? 16 : 1;
            int slash = path.IndexOf('/', Drive.IsMatch(path) ? 4 : 1);
            var pending = new Dictionary<uint, bool>();
            bool sentFile = false;
            (int Size, uint Modified) file = default;
            while (!sentFile)
            {
                while (!sentFile && pending.Count < window)
                {
                    bool directory = slash >= 0;
                    pending.Add(await Send(Lstat, directory ? Utf8.GetBytes(path[..slash]) : encoded), directory);
                    if (directory) slash = path.IndexOf('/', slash + 1);
                    else sentFile = true;
                }
                while (pending.Count > 0)
                {
                    var reply = await Receive(Attrs);
                    if (!pending.Remove(reply.Id, out bool isDirectory)) throw new IOException();
                    var attributes = Inspect(reply, isDirectory);
                    if (!isDirectory) file = attributes;
                }
            }
            var real = await Receive(Name, await Send(RealPath, encoded));
            if (real.Number() != 1 || !real.Bytes().SequenceEqual(encoded))
                throw new Rejected("只支持原路径下的普通图片文件。");
            return file;
        }

        internal async Task<(byte[] Data, string Mime)> FetchAsync(string path)
        {
            await Receive(Version, await Send(Init, null));
            byte[] encoded = Utf8.GetBytes(path);
            var before = await InspectPath(path, encoded);
            byte[] handle = (await Receive(Handle, await Send(Open, encoded))).Bytes().ToArray();
            if (handle.Length is 0 or > 256) throw new IOException();
            if (Inspect(await Receive(Attrs, await Send(Fstat, handle))) != before)
                throw new Rejected("图片已变化，请重新确认。");
            var data = new byte[before.Size];
            // Validate the first block before pipelining the rest over high RTT
            // relay links. Responses may arrive out of order or be short.
            var pending = new Dictionary<uint, (int Offset, int Count)>();
            int next = 0;
            string? mime = null;
            while (next < data.Length || pending.Count > 0)
            {
                while (next < data.Length && pending.Count < (mime == null ? 1 : 16))
                {
                    int count = Math.Min(Block, data.Length - next);
                    pending.Add(await Send(Read, handle, next, count), (next, count));
                    next += count;
                }
                var reply = await Receive(Data);
                if (!pending.Remove(reply.Id, out var range)) throw new IOException();
                int read = CopyBlock(reply, data, range);
                if (read < range.Count)
                {
                    int offset = range.Offset + read, count = range.Count - read;
                    pending.Add(await Send(Read, handle, offset, count), (offset, count));
                }
                if (mime == null && range.Offset + read >= 16) mime = MimeType(path, data);
            }
            if ((await Receive(Status, await Send(Read, handle, data.Length, 1))).Number() != 1 ||
                (await Receive(Status, await Send(Close, handle))).Number() != 0 ||
                before != await InspectPath(path, encoded, recheck: true))
                throw new Rejected("图片已变化，请重新确认。");
            return (data, mime!);
        }

        private static int CopyBlock(Reply reply, byte[] data, (int Offset, int Count) range)
        {
            var bytes = reply.Bytes();
            if (bytes.Length == 0 || bytes.Length > range.Count) throw new IOException();
            bytes.CopyTo(data.AsSpan(range.Offset));
            return bytes.Length;
        }
    }
}
