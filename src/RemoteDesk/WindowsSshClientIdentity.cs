using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RemoteDesk;

internal static class WindowsSshClientIdentity
{
    private static readonly string[] Defaults = ["id_ed25519", "id_ecdsa", "id_rsa"];

    // The caller must obtain local consent before allowing creation of a missing default key.
    internal static Task<WindowsSshPublicKey> PrepareAsync(string? privatePath, CancellationToken token) =>
        PrepareInDirectoryAsync(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
            privatePath, token);

    internal static async Task<WindowsSshPublicKey> PrepareInDirectoryAsync(
        string directory, string? privatePath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!string.IsNullOrWhiteSpace(privatePath))
            {
                string path = LocalPath(privatePath.Trim());
                if (path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请选择本机 SSH 私钥路径，程序只读取旁边的 .pub 公钥。");
                using var explicitFolder = SshFileSafety.PinDirectories(Path.GetDirectoryName(path)!, create: false);
                return Existing(path) ?? throw new IOException("未找到所选密钥对，请重新选择本机 SSH 私钥。");
            }

            directory = LocalPath(directory);
            using var folder = SshFileSafety.PinDirectories(directory);
            if (FindDefault(directory) is { } existing) return existing;

            // Serialize creators without opening or deleting another process's lock file.
            using var writer = new FileStream(Path.Combine(directory, ".remotedesk-keygen.lock"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (FindDefault(directory) is { } created) return created;
            return await GenerateAsync(directory, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or Win32Exception)
        {
            throw new IOException("无法访问本机 SSH 密钥目录或系统 OpenSSH 工具，请检查路径和权限。", e);
        }
    }

    private static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path.AsSpan(2).Contains(':') || new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("请使用本机磁盘上的完整 SSH 密钥路径。");
        return Path.GetFullPath(path);
    }

    private static WindowsSshPublicKey? FindDefault(string directory)
    {
        foreach (string name in Defaults)
            if (Existing(Path.Combine(directory, name)) is { } pair) return pair;
        return null;
    }

    private static bool RegularFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new IOException("SSH 密钥必须是本机普通文件，不能使用目录、重解析点或符号链接。");
        return true;
    }

    private static WindowsSshPublicKey? Existing(string path)
    {
        // Never read, copy or derive public material from a user's private key.
        bool hasPrivate = RegularFile(path), hasPublic = RegularFile(path + ".pub");
        if (!hasPrivate && !hasPublic) return null;
        string name = Path.GetFileName(path);
        if (!hasPrivate || !hasPublic || new FileInfo(path).Length == 0)
            throw new IOException($"密钥对不完整，请检查 {name} 和 {name}.pub，或手动选择其他密钥。原文件已保留。");
        WindowsSshPublicKey key;
        try { key = WindowsSshPublicKey.ReadPublicFile(path + ".pub"); }
        catch (FormatException e) { throw new IOException($"无法识别 {name}.pub，请核对对应的 OpenSSH 公钥。", e); }
        bool matches = name.ToLowerInvariant() switch
        {
            "id_ed25519" => key.Text.StartsWith("ssh-ed25519 ", StringComparison.Ordinal),
            "id_ecdsa" => key.Text.StartsWith("ecdsa-sha2-", StringComparison.Ordinal),
            "id_rsa" => key.Text.StartsWith("ssh-rsa ", StringComparison.Ordinal),
            _ => true
        };
        if (!matches) throw new IOException($"{name}.pub 的算法与默认密钥名称不一致，请核对密钥对。");
        return key;
    }

    private static async Task<WindowsSshPublicKey> GenerateAsync(string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string bin = Path.Combine(Environment.SystemDirectory, "OpenSSH");
        using var tools = SshFileSafety.PinDirectories(bin, create: false);
        string tool = Path.Combine(bin, "ssh-keygen.exe");
        if (!RegularFile(tool)) throw new IOException("请先安装 Windows OpenSSH 客户端。");
        using var executable = SshFileSafety.OpenPath(tool, directory: false);
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new IOException("无法确认本机 Windows 账号。");
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(true, false);
        access.SetOwner(owner);
        access.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var stage = new DirectoryInfo(Path.Combine(directory, ".remotedesk-" + Guid.NewGuid().ToString("N")));
        stage.Create(access);
        try
        {
            using var pinned = SshFileSafety.PinDirectories(stage.FullName, create: false);
            string temporary = Path.Combine(stage.FullName, Defaults[0]);
            try
            {
                await RunKeygenAsync(tool, stage.FullName, token).ConfigureAwait(false);
                var key = Existing(temporary) ?? throw new IOException("OpenSSH 未生成完整的密钥对。");
                ProtectGeneratedKey(temporary, owner);
                token.ThrowIfCancellationRequested();
                if (FindDefault(directory) is not null)
                    throw new IOException("生成期间默认密钥已变化，请重新核对。原文件已保留。");
                // Both moves stay on one volume. Never replace a concurrently created key.
                string target = Path.Combine(directory, Defaults[0]);
                File.Move(temporary + ".pub", target + ".pub", overwrite: false);
                try { File.Move(temporary, target, overwrite: false); }
                catch (IOException e)
                {
                    // A different creator may now own either destination, so never delete them here.
                    throw new IOException("已写入新公钥，但未能保存私钥。请检查 id_ed25519 和 id_ed25519.pub，现有私钥未被覆盖。", e);
                }
                return key;
            }
            finally
            {
                File.Delete(temporary);
                File.Delete(temporary + ".pub");
            }
        }
        finally { stage.Delete(); }
    }

    private static void ProtectGeneratedKey(string path, SecurityIdentifier owner)
    {
        using var pinned = SshFileSafety.OpenPath(path, directory: false);
        var permissions = new FileSecurity();
        permissions.SetAccessRuleProtection(true, false);
        permissions.SetOwner(owner);
        permissions.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        var file = new FileInfo(path);
        file.SetAccessControl(permissions);
        var applied = file.GetAccessControl();
        var rules = applied.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!applied.AreAccessRulesProtected || applied.GetOwner(typeof(SecurityIdentifier)) != owner ||
            rules.Length != 1 || rules[0].IdentityReference != owner || rules[0].AccessControlType != AccessControlType.Allow ||
            rules[0].FileSystemRights != FileSystemRights.FullControl)
            throw new IOException("无法将新私钥的访问权限限定到当前账号，未保存密钥。");
    }

    private static async Task RunKeygenAsync(string executable, string directory, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, WorkingDirectory = directory, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-C", "RemoteDesk", "-f", Defaults[0] }
        };
        using var child = Process.Start(start) ?? throw new IOException("无法启动系统 ssh-keygen。");
        child.StandardInput.Close(); // Never confirm an overwrite prompt.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException("创建 SSH 密钥超时，请检查系统 OpenSSH 客户端。");
        }
        if (child.ExitCode != 0) throw new IOException("系统 ssh-keygen 未能创建 SSH 密钥，请检查本机目录权限。");
    }
}
