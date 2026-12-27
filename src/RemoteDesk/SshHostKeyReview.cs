using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteDesk;

// Changes only RemoteDesk's host key for the selected relay identity after an
// independently obtained fingerprint matches the key received from SSH.
internal sealed class SshHostKeyReview
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _path, _alias, _key;
    private readonly byte[]? _original;
    private readonly HashSet<string> _matched;
    internal string Fingerprint { get; }
    internal bool AlreadyTrusted { get; }
    internal bool HasPreviousEd25519 { get; }

    internal bool MatchesDevice(string? reported)
    {
        if (reported == null) return false;
        if (!string.Equals(reported, Fingerprint, StringComparison.Ordinal))
            throw new InvalidDataException("SSH 服务和被控端记录的主机身份不同。请确认选择了正确的 Windows 或 WSL 系统。原有记录已保留。");
        return true;
    }

    // The fallback dialog accepts either a fingerprint or the complete
    // ssh-keygen -lf line, never a partial match in arbitrary/multiline text.
    internal static string? ParseFingerprint(string input)
    {
        string line = input.Trim();
        if (line.Length > 1024 || line.Contains('\n') || line.Contains('\r')) return null;
        string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string value = fields.Length == 1 ? fields[0] :
            fields.Length >= 3 && fields[0] == "256" && fields[^1] == "(ED25519)" ? fields[1] : "";
        return value.Length == 50 && value.StartsWith("SHA256:", StringComparison.Ordinal) &&
            value[7..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/') ? value : null;
    }

    internal static async Task<byte[]> ObserveAsync(SshRelayConnection connection, CancellationToken token)
    {
        using var port = new SshLocalForwarder(connection.Stream, connection);
        using var method = new NoneAuthenticationMethod("remotedesk");
        var info = new ConnectionInfo("127.0.0.1", port.Port, method.Username, method) { Timeout = TimeSpan.FromSeconds(12) };
        foreach (string algorithm in info.HostKeyAlgorithms.Keys.Where(k => k != "ssh-ed25519").ToArray())
            info.HostKeyAlgorithms.Remove(algorithm);
        using var probe = new SshClient(info);
        byte[]? key = null;
        probe.HostKeyReceived += (_, e) => { key = e.HostKey.ToArray(); e.CanTrust = false; };
        try { await probe.ConnectAsync(token).ConfigureAwait(false); }
        catch (SshException) { token.ThrowIfCancellationRequested(); }
        return key ?? throw new IOException("目标未提供 Ed25519 主机密钥。可在终端使用 OpenSSH 核对该服务器使用的其他算法。");
    }

    private SshHostKeyReview(string path, string alias, byte[] key, byte[]? original, string[] rows)
    {
        if (key.Length != 51 || BinaryPrimitives.ReadUInt32BigEndian(key) != 11 ||
            !key.AsSpan(4, 11).SequenceEqual("ssh-ed25519"u8) || BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(15)) != 32)
            throw new InvalidDataException("SSH 主机公钥格式无效。");
        _path = path; _alias = alias; _original = original;
        _key = Convert.ToBase64String(key);
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
        _matched = rows.ToHashSet(StringComparer.Ordinal);
        var ed25519 = new List<string>();
        foreach (var row in _matched)
        {
            string[] fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || (fields[0] != alias && !fields[0].StartsWith("|1|", StringComparison.Ordinal)) ||
                fields[1] is not ("ssh-ed25519" or "ssh-rsa" or "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521"))
                throw new IOException("该目标使用共享、撤销或自定义的 SSH 信任记录。请在 OpenSSH 中核对该条记录。");
            if (fields[1] == "ssh-ed25519") ed25519.Add(fields[2]);
        }
        HasPreviousEd25519 = ed25519.Count != 0;
        AlreadyTrusted = HasPreviousEd25519 && ed25519.All(k => k == _key);
    }

    internal static async Task<SshHostKeyReview> ReadAsync(string path, string relayPin, string deviceId,
        byte[] key, CancellationToken token)
    {
        string alias = SshTerminalLauncher.HostKeyAlias(relayPin, deviceId);
        var (bytes, rows) = await SnapshotAsync(path, alias, token).ConfigureAwait(false);
        return new(path, alias, key, bytes, rows);
    }

    // Fast path for an existing terminal login. OpenSSH still verifies the
    // actual handshake against the records. This never edits a file.
    internal static async Task<bool> HasTrustedHostAsync(string path, string alias, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        var (_, rows) = await SnapshotAsync(path, alias, token).ConfigureAwait(false);
        return rows.Any(row => !row.StartsWith('@'));
    }

    internal static async Task<bool> HasSavedFingerprintAsync(string path, string alias, string reported, CancellationToken token)
    {
        var (_, rows) = await SnapshotAsync(path, alias, token).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || fields[1] != "ssh-ed25519") continue;
            byte[] blob = new byte[51];
            if (Convert.TryFromBase64String(fields[2], blob, out int length) && length == blob.Length &&
                "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=') == reported) return true;
        }
        return false;
    }

    private static async Task<(byte[]? Bytes, string[] Rows)> SnapshotAsync(string path, string alias, CancellationToken token)
    {
        using var directory = SshFileSafety.PinDirectories(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) return (null, []);
        using var file = new FileStream(SshFileSafety.OpenPath(path, directory: false), FileAccess.Read);
        if (file.Length > 1024 * 1024) throw new IOException("SSH 主机记录超过 1 MiB。");
        byte[] bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        // Let OpenSSH resolve hashed aliases, patterns and markers. Keep the file
        // read-locked until both the snapshot and the lookup have completed.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe"))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
              StandardOutputEncoding = Utf8 };
        foreach (string arg in new[] { "-F", alias, "-f", path }) start.ArgumentList.Add(arg);
        using var lookup = Process.Start(start) ?? throw new IOException("无法启动 ssh-keygen。");
        Task<string> stdout = lookup.StandardOutput.ReadToEndAsync(token), stderr = lookup.StandardError.ReadToEndAsync(token);
        try { await lookup.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { if (!lookup.HasExited) lookup.Kill(); throw; }
        string output = await stdout.ConfigureAwait(false), error = await stderr.ConfigureAwait(false);
        if (lookup.ExitCode is not (0 or 1) || !string.IsNullOrWhiteSpace(error))
            throw new IOException("OpenSSH 无法解析已保存的主机记录。");
        string[] rows = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !s.StartsWith('#')).ToArray();
        if (lookup.ExitCode == 0 && rows.Length == 0) throw new IOException("OpenSSH 返回了无法解析的主机记录。");
        return (bytes, rows);
    }

    internal void Confirm(string expected)
    {
        if (!string.Equals(ParseFingerprint(expected), Fingerprint, StringComparison.Ordinal))
            throw new InvalidDataException("输入的指纹与 SSH 主机不符。");
        if (AlreadyTrusted) return;
        string original = _original is null ? "" : Utf8.GetString(_original);
        var output = new StringBuilder();
        var found = new HashSet<string>(StringComparer.Ordinal);
        string hostField = _alias;
        foreach (var line in System.Text.RegularExpressions.Regex.Split(original, "(?<=\n)"))
        {
            var row = line.Trim();
            if (!_matched.Contains(row)) { output.Append(line); continue; }
            found.Add(row);
            if (row.StartsWith("|1|", StringComparison.Ordinal))
                hostField = row.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
            // A previously used algorithm can remain valid when an Ed25519
            // key is enrolled for the first time on the same SSH server.
            if (!HasPreviousEd25519) output.Append(line);
        }
        if (!found.SetEquals(_matched)) throw new IOException("SSH 主机记录已更改，请重新核对。");
        if (output.Length > 0 && output[^1] != '\n') output.Append('\n');
        output.Append(hostField).Append(" ssh-ed25519 ").Append(_key).Append('\n');
        SshAliasConfig.ReplaceKnownHosts(_path, _original, Utf8.GetBytes(output.ToString()));
    }
}
