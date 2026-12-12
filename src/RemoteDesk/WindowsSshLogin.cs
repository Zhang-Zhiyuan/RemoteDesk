using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace RemoteDesk;

// Public material only. Never carry over options, comments or additional keys
// from the clipboard into authorized_keys.
internal sealed class WindowsSshPublicKey
{
    internal string Text { get; }
    public string Fingerprint { get; }
    private WindowsSshPublicKey(string algorithm, byte[] blob)
    {
        Text = algorithm + " " + Convert.ToBase64String(blob);
        Fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
    }

    internal static WindowsSshPublicKey Parse(string line)
    {
        line = line.Trim();
        if (line.Length > 16384 || line.Any(c => char.IsControl(c) && c != '\t'))
            throw new FormatException("请只粘贴一行 .pub 公钥。");
        var fields = line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2 || fields[0] is not ("ssh-ed25519" or "ssh-rsa" or
            "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521"))
            throw new FormatException("只接受 Ed25519、RSA 或 ECDSA 的 .pub 公钥。请勿粘贴私钥或密码。");
        byte[] blob = Convert.FromBase64String(fields[1]);
        int offset = 0;
        ReadOnlySpan<byte> Next()
        {
            if (blob.Length - offset < 4) throw new FormatException("公钥不完整。");
            int length = BinaryPrimitives.ReadInt32BigEndian(blob.AsSpan(offset));
            offset += 4;
            if (length <= 0 || length > blob.Length - offset) throw new FormatException("公钥格式错误。");
            offset += length;
            return blob.AsSpan(offset - length, length);
        }
        string algorithm = fields[0];
        bool valid = Next().SequenceEqual(Encoding.ASCII.GetBytes(algorithm)) && algorithm switch
        {
            "ssh-ed25519" => Next().Length == 32,
            "ssh-rsa" => ValidRsa(Next(), Next()),
            _ => Next().SequenceEqual(Encoding.ASCII.GetBytes(algorithm[11..])) && ValidPoint(algorithm, Next())
        };
        if (!valid || offset != blob.Length) throw new FormatException("公钥类型、长度或数据无效。RSA 至少需要 2048 位。");
        return new WindowsSshPublicKey(algorithm, blob);
    }

    private static bool ValidRsa(ReadOnlySpan<byte> exponent, ReadOnlySpan<byte> modulus)
    {
        static bool Positive(ReadOnlySpan<byte> field) =>
            field[0] < 128 && (field[0] > 0 || field.Length > 1 && field[1] >= 128);
        if (!Positive(exponent) || !Positive(modulus)) return false;
        exponent = exponent.TrimStart((byte)0);
        modulus = modulus.TrimStart((byte)0);
        return exponent.Length <= 8 && (exponent.Length > 1 || exponent[0] >= 3) && (exponent[^1] & 1) == 1 &&
            (modulus.Length > 256 || modulus.Length == 256 && modulus[0] >= 128) && (modulus[^1] & 1) == 1;
    }

    private static bool ValidPoint(string algorithm, ReadOnlySpan<byte> point)
    {
        var (size, curve) = algorithm[^3..] switch
        {
            "256" => (32, ECCurve.NamedCurves.nistP256),
            "384" => (48, ECCurve.NamedCurves.nistP384),
            _ => (66, ECCurve.NamedCurves.nistP521)
        };
        if (point.Length != 1 + 2 * size || point[0] != 4) return false;
        try
        {
            using var key = ECDsa.Create(new ECParameters { Curve = curve,
                Q = new ECPoint { X = point.Slice(1, size).ToArray(), Y = point[(size + 1)..].ToArray() } });
            return true;
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException) { return false; }
    }

    internal static WindowsSshPublicKey ReadPublicFile(string path)
    {
        if (!path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(path)
            || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new IOException("请选择本机 .pub 公钥文件。");
        path = Path.GetFullPath(path);
        if (new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable) || !File.Exists(path))
            throw new IOException("未找到本机公钥文件。");
        using var dirs = SshFileSafety.PinDirectories(Path.GetDirectoryName(path)!, create: false);
        using var stream = new FileStream(SshFileSafety.OpenPath(path, directory: false), FileAccess.Read);
        if (stream.Length > 16384) throw new IOException("公钥文件过大。");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }
}

internal sealed record WindowsSshLogin(string FilePath, bool Shared)
{
    private const string Marker = " RemoteDesk-Windows";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Username => Environment.UserDomainName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
        ? Environment.UserName : Environment.UserDomainName + "\\" + Environment.UserName;

    internal static async Task<WindowsSshLogin> InspectAsync()
    {
        string executable = Path.Combine(Environment.SystemDirectory, "OpenSSH", "sshd.exe");
        string? service = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\sshd", "ImagePath", null) as string;
        if (service is null || !File.Exists(executable))
            throw new IOException("请先到「公网中继 → 中继设置 → 本机 SSH」检查并准备 Windows SSH。");
        if (!string.Equals(service.Trim().Trim('"'), executable, StringComparison.OrdinalIgnoreCase)
            || !SshTerminalLauncher.IsValidUsername(Username))
            throw new IOException("自定义 SSH 服务或账号，请由管理员手动配置公钥。");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-T", "-C", "user=" + Username.ToLowerInvariant() + ",host=localhost,addr=127.0.0.1" } };
        using var process = Process.Start(start) ?? throw new IOException("无法检查 Windows SSH。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            throw new IOException("Windows SSH 检查超时，请稍后重试。");
        }
        await errors.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new IOException("无法读取 Windows SSH 配置，请用管理员权限在被控机检查服务。");
        return FromOptions(await output.ConfigureAwait(false));
    }

    internal static WindowsSshLogin FromOptions(string options)
    {
        var lines = options.ToLowerInvariant().Split('\n', StringSplitOptions.TrimEntries);
        if (!lines.Contains("pubkeyauthentication yes") ||
            !lines.Any(l => l is "authenticationmethods any" or "authenticationmethods publickey"))
            throw new IOException("此 SSH 服务不允许单独使用公钥登录。请联系管理员。");
        string shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ssh", "administrators_authorized_keys");
        string? option = lines.SingleOrDefault(l => l.StartsWith("authorizedkeysfile ", StringComparison.Ordinal))?.Replace('\\','/');
        if (option == "authorizedkeysfile __programdata__/ssh/administrators_authorized_keys" ||
            string.Equals(option, "authorizedkeysfile " + shared.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return new(shared, true);
        return option switch
        {
            "authorizedkeysfile .ssh/authorized_keys" or "authorizedkeysfile .ssh/authorized_keys .ssh/authorized_keys2" =>
                new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "authorized_keys"), false),
            _ => throw new IOException("检测到自定义公钥位置，请由管理员手动配置。")
        };
    }

    internal static WindowsSshPublicKey[] Managed(string contents)
    {
        var keys = new List<WindowsSshPublicKey>();
        foreach (string line in contents.Split('\n'))
        {
            string value = line.TrimEnd('\r');
            if (!value.EndsWith(Marker, StringComparison.Ordinal)) continue;
            try
            {
                var key = WindowsSshPublicKey.Parse(value);
                if (value == key.Text + Marker) keys.Add(key);
            }
            catch (FormatException) { }
        }
        return keys.ToArray();
    }

    internal static string Edit(string contents, WindowsSshPublicKey key, bool remove)
    {
        string line = key.Text + Marker;
        var lines = contents.Split('\n');
        if (remove)
        {
            string result = string.Join('\n', lines.Where(l => l.TrimEnd('\r') != line));
            if (result == contents) throw new IOException("没有找到由 RemoteDesk 添加的这把公钥，请重新查看。");
            return result;
        }
        // Also catch keys with from=, command= or other restrictions. Appending
        // the same key without those restrictions would change its effective access.
        string data = key.Text.Split(' ')[1].TrimEnd('=');
        if (lines.Any(l => !l.TrimStart('\uFEFF',' ','\t').StartsWith('#') && l.Contains(data, StringComparison.Ordinal)))
            throw new IOException("此公钥已在授权文件中。原有设置和限制已保留。");
        return contents + (contents.Length == 0 || contents.EndsWith('\n') ? "" : "\r\n") + line + "\r\n";
    }

    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private FileSecurity Permissions(FileInfo file)
    {
        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier owner = Shared ? Admins : identity.User ?? throw new IOException("无法确认本机账号。");
        if (!file.Exists)
        {
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(owner);
            foreach (var sid in new[] { owner, Admins, SystemAccount }.Distinct())
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            return acl;
        }
        var existing = file.GetAccessControl();
        bool Expected(IdentityReference? sid) => sid == Admins || sid == SystemAccount || sid == owner;
        if (!Expected(existing.GetOwner(typeof(SecurityIdentifier))) ||
            existing.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow && !Expected(rule.IdentityReference)))
            throw new IOException("原公钥文件的权限不符合 Windows SSH 要求，已保留原文件。请由管理员核对。");
        return existing;
    }

    private string Read()
    {
        if (!File.Exists(FilePath)) return "";
        using var stream = new FileStream(SshFileSafety.OpenPath(FilePath, directory: false), FileAccess.Read);
        if (stream.Length > 1024 * 1024) throw new IOException("授权文件过大，请手动管理。");
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        string result = Utf8.GetString(bytes);
        if (result.Contains('\0')) throw new IOException("授权文件不是 UTF-8，请手动管理。");
        return result;
    }

    internal WindowsSshPublicKey[] List()
    {
        if (!File.Exists(FilePath)) return [];
        using var directories = SshFileSafety.PinDirectories(Path.GetDirectoryName(FilePath)!, create: false);
        return Managed(Read());
    }

    internal void Change(WindowsSshPublicKey key, bool remove)
    {
        string folder = Path.GetDirectoryName(FilePath)!;
        using var directories = SshFileSafety.PinDirectories(folder, create: !remove);
        // Serialize RemoteDesk writers, including separate Windows sessions.
        using var exclusive = new FileStream(FilePath + ".remotedesk.lock", FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var file = new FileInfo(FilePath);
        bool exists = file.Exists;
        string original = Read();
        var updated = Utf8.GetBytes(Edit(original, key, remove));
        if (updated.Length > 1024 * 1024) throw new IOException("授权文件将超过 1 MiB，请手动管理。");
        var acl = Permissions(file);
        string temp = Path.Combine(folder, ".remotedesk-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.FullControl,
            FileShare.None, 4096, FileOptions.WriteThrough, acl))
        {
            try { stream.Write(updated); stream.Flush(true); }
            catch { stream.Dispose(); File.Delete(temp); throw; }
        }
        try
        {
            if (exists != File.Exists(FilePath) || Read() != original) throw new IOException("授权文件已变化，请重新检查。");
            if (exists) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
        }
        finally { File.Delete(temp); }
    }
}
