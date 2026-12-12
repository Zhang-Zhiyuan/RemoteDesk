using System.Buffers.Binary;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class WindowsSshLoginTests
{
    // Synthetic SSH blob containing bytes 1..32. No user keys or sshd are involved.
    private const string Ed = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g";
    private const string Fingerprint = "SHA256:mKqU+0K8OhKmA8bBQi9Rz0Q5l7/g160hIP+rJYSTNj4";
    private const string Options = "PubkeyAuthentication yes\r\nAuthenticationMethods any\r\nAuthorizedKeysFile ";

    private static string Encode(string algorithm, params byte[][] fields)
    {
        using var blob = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields.Prepend(Encoding.ASCII.GetBytes(algorithm)))
        {
            BinaryPrimitives.WriteInt32BigEndian(length, field.Length);
            blob.Write(length);
            blob.Write(field);
        }
        return algorithm + " " + Convert.ToBase64String(blob.ToArray());
    }

    [Fact]
    public void FingerprintCoversOnlyTheDecodedBlobAndCommentsAreDropped()
    {
        var key = WindowsSshPublicKey.Parse("\t" + Ed.Replace(" ", "\t ") + " 测试用户 @ fixture\r\n");
        Assert.Equal(Ed, key.Text);
        Assert.Equal(Fingerprint, key.Fingerprint);
    }

    [Fact]
    public void AcceptsEphemeralRsaAndStandardEcdsaCurves()
    {
        using var rsa = RSA.Create(2048);
        var fields = rsa.ExportParameters(false);
        string line = Encode("ssh-rsa", fields.Exponent!, [0, .. fields.Modulus!]);
        Assert.Equal(line, WindowsSshPublicKey.Parse(line).Text);
        foreach (var curve in new[] { ECCurve.NamedCurves.nistP256, ECCurve.NamedCurves.nistP384, ECCurve.NamedCurves.nistP521 })
        {
            using var ec = ECDsa.Create(curve);
            var point = ec.ExportParameters(false).Q;
            string name = "nistp" + ec.KeySize;
            line = Encode("ecdsa-sha2-" + name, Encoding.ASCII.GetBytes(name), [4, .. point.X!, .. point.Y!]);
            Assert.Equal(line, WindowsSshPublicKey.Parse(line).Text);
        }
    }

    [Fact]
    public void RejectsWrongAlgorithmsMalformedLengthsOptionsAndMultipleLines()
    {
        foreach (var line in new[]
        {
            "", "-----BEGIN OPENSSH PRIVATE KEY-----", "ssh-ed25519 not/base64!", "ssh-ed25519 /////w==",
            "restrict " + Ed, Ed + "\r\n" + Ed, Ed + "\0", Ed + " " + new string('x', 16384),
            Ed.Replace("ssh-ed25519 ", "ssh-rsa "), Encode("ssh-dss", new byte[32]),
            Encode("ssh-ed25519", new byte[31]), Encode("ssh-ed25519", new byte[32], [1]),
            Encode("ecdsa-sha2-nistp256", "nistp384"u8.ToArray(), new byte[65]),
            Encode("ecdsa-sha2-nistp256", "nistp256"u8.ToArray(), [4, .. new byte[64]]),
            Encode("ecdsa-sha2-nistp256", "nistp256"u8.ToArray(), new byte[65])
        })
            Assert.Throws<FormatException>(() => WindowsSshPublicKey.Parse(line));
    }

    [Fact]
    public void RejectsUndersizedRsaAndInvalidExponents()
    {
        using var rsa = RSA.Create(2048);
        var fields = rsa.ExportParameters(false);
        byte[] modulus = [0, .. fields.Modulus!];
        foreach (byte[] exponent in new[] { new byte[] { 0 }, new byte[] { 1 }, new byte[] { 2 } })
            Assert.Throws<FormatException>(() => WindowsSshPublicKey.Parse(Encode("ssh-rsa", exponent, modulus)));
        // 256 significant bytes do not necessarily encode 2048 significant bits.
        byte[] shortModulus = fields.Modulus!;
        shortModulus[0] = 0x7f;
        Assert.Throws<FormatException>(() => WindowsSshPublicKey.Parse(Encode("ssh-rsa", fields.Exponent!, shortModulus)));
    }

    [Fact]
    public void ReadsOneOwnedPublicFileAndRejectsUnexpectedExtensionsAndOversizedFiles()
    {
        using var scratch = new Scratch();
        string path = Path.Combine(scratch.Root, "测试公钥.PUB");
        File.WriteAllText(path, Ed + " fixture\r\n", new UTF8Encoding(true));
        Assert.Equal(Fingerprint, WindowsSshPublicKey.ReadPublicFile(path).Fingerprint);
        Assert.Throws<IOException>(() => WindowsSshPublicKey.ReadPublicFile(path + ".txt"));
        Assert.Throws<IOException>(() => WindowsSshPublicKey.ReadPublicFile("relative.pub"));
        Assert.Throws<IOException>(() => WindowsSshPublicKey.ReadPublicFile(path + ":stream.pub"));
        File.WriteAllText(path, new string('x', 16385));
        Assert.Throws<IOException>(() => WindowsSshPublicKey.ReadPublicFile(path));
    }

    [Fact]
    public void ResolvesDefaultLocationsFromTextOnly()
    {
        // Never call List/Change on the result of FromOptions.
        foreach (string value in new[] { ".ssh/authorized_keys", ".ssh/authorized_keys .ssh/authorized_keys2" })
        {
            var result = WindowsSshLogin.FromOptions(Options + value);
            Assert.False(result.Shared);
            Assert.EndsWith(Path.Combine(".ssh", "authorized_keys"), result.FilePath);
        }
        string common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                     "ssh", "administrators_authorized_keys");
        foreach (string value in new[] { @"__PROGRAMDATA__\ssh\administrators_authorized_keys", common })
        {
            var result = WindowsSshLogin.FromOptions(Options.Replace(" any", " publickey") + value);
            Assert.True(result.Shared);
            Assert.Equal(common, result.FilePath, ignoreCase: true);
        }
    }

    [Fact]
    public void RejectsCustomLocationsOrMethodsRequiringMoreThanAPublicKey()
    {
        foreach (string options in new[]
        {
            "", Options + "none", Options + ".ssh/other", Options + ".ssh/authorized_keys C:/other",
            Options + "__PROGRAMDATA__/ssh/administrators_authorized_keys.extra",
            Options.Replace(" yes", " no") + ".ssh/authorized_keys",
            Options.Replace(" any", " publickey,password") + ".ssh/authorized_keys",
            Options.Replace(" any", " password") + ".ssh/authorized_keys"
        })
            Assert.Throws<IOException>(() => WindowsSshLogin.FromOptions(options));
    }

    [Fact]
    public void DoesNotGrantAnUnrestrictedDuplicateOrRevokeAnUnmanagedRecord()
    {
        var key = WindowsSshPublicKey.Parse(Ed);
        foreach (string original in new[] { Ed, "restrict " + Ed,
            "from=\"192.0.2.7\",command=\"echo test\" " + Ed + " existing", "\uFEFF\t" + Ed })
        {
            Assert.Throws<IOException>(() => WindowsSshLogin.Edit(original, key, remove: false));
            Assert.Throws<IOException>(() => WindowsSshLogin.Edit(original, key, remove: true));
            Assert.Empty(WindowsSshLogin.Managed(original));
        }
    }

    [Fact]
    public void RevocationOnlyRemovesExactManagedLinesAndPreservesLineEndings()
    {
        var key = WindowsSshPublicKey.Parse(Ed);
        string managed = WindowsSshLogin.Edit("", key, remove: false);
        string untouched = "# " + managed + "restrict " + managed + "unknown !!! RemoteDesk-Windows\n" + Ed + " other\r\n";
        Assert.Empty(WindowsSshLogin.Managed(untouched));
        Assert.Equal(untouched, WindowsSshLogin.Edit(managed + untouched, key, remove: true));
        Assert.StartsWith("# no newline\r\n" + Ed, WindowsSshLogin.Edit("# no newline", key, remove: false));
    }

    // File.Replace may change the SDDL auto-inheritance bookkeeping flag (AI).
    // Compare the actual owner, protection flag and every access rule instead.
    private static void AssertPrivateAcl(string path)
    {
        var acl = new FileInfo(path).GetAccessControl();
        using var current = WindowsIdentity.GetCurrent();
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(current.User, acl.GetOwner(typeof(SecurityIdentifier)));
        var allowed = new[] { current.User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Assert.Equal(allowed.Distinct().Count(), rules.Length);
        foreach (var sid in allowed)
            Assert.Contains(rules, r => r.IdentityReference.Equals(sid) && !r.IsInherited &&
                r.AccessControlType == AccessControlType.Allow && r.FileSystemRights == FileSystemRights.FullControl &&
                r.InheritanceFlags == InheritanceFlags.None && r.PropagationFlags == PropagationFlags.None);
    }

    [Fact]
    public void CreatesProtectedFileAndPreservesExistingAclAndUnmanagedLinesThroughReplacement()
    {
        using var scratch = new Scratch();
        var login = scratch.Login;
        var key = WindowsSshPublicKey.Parse(Ed);
        Assert.Empty(login.List());
        Assert.False(File.Exists(login.FilePath));
        login.Change(key, remove: false);
        Assert.Equal(Fingerprint, Assert.Single(login.List()).Fingerprint);
        AssertPrivateAcl(login.FilePath);
        string old = "# 既有备注\nrestrict " + Encode("ssh-ed25519", Enumerable.Repeat((byte)7, 32).ToArray()) + " existing\r\n";
        File.WriteAllText(login.FilePath, old);
        login.Change(key, remove: false);
        AssertPrivateAcl(login.FilePath);
        Assert.StartsWith(old, File.ReadAllText(login.FilePath));
        Assert.Throws<IOException>(() => login.Change(key, remove: false));
        login.Change(key, remove: true);
        Assert.Equal(Encoding.UTF8.GetBytes(old), File.ReadAllBytes(login.FilePath));
        Assert.Empty(login.List());
        AssertPrivateAcl(login.FilePath);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(login.FilePath)!, "*.tmp"));
    }

    [Fact]
    public void ConcurrentWriterLeavesTheOtherWritersLockAndFileUntouched()
    {
        using var scratch = new Scratch();
        var login = scratch.Login;
        var key = WindowsSshPublicKey.Parse(Ed);
        login.Change(key, remove: false);
        byte[] original = File.ReadAllBytes(login.FilePath);
        string lockPath = login.FilePath + ".remotedesk.lock";
        using (new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            Assert.ThrowsAny<IOException>(() => login.Change(key, remove: true));
            Assert.Equal(original, File.ReadAllBytes(login.FilePath));
        }
        login.Change(key, remove: true);
        Assert.Empty(login.List());
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void RejectsInvalidContentsAndWouldOverflowWithoutChangingExistingFile()
    {
        using var scratch = new Scratch();
        var login = scratch.Login;
        var key = WindowsSshPublicKey.Parse(Ed);
        login.Change(key, remove: false);
        foreach (string original in new[] { "# comment\0", "#" + new string('a', 1024 * 1024 - 2) })
        {
            File.WriteAllText(login.FilePath, original);
            Assert.Throws<IOException>(() => login.Change(key, remove: false));
            Assert.Equal(original, File.ReadAllText(login.FilePath));
        }
    }

    [Fact]
    public void SharedStoreUsesOnlySystemAndAdministratorsOnElevatedWindows()
    {
        using var current = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(current).IsInRole(WindowsBuiltInRole.Administrator)) return;
        using var scratch = new Scratch();
        var login = scratch.Login with { Shared = true };
        var key = WindowsSshPublicKey.Parse(Ed);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        foreach (bool remove in new[] { false, true })
        {
            login.Change(key, remove);
            var acl = new FileInfo(login.FilePath).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            Assert.Equal(admins, acl.GetOwner(typeof(SecurityIdentifier)));
            var entries = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Assert.Equal(2, entries.Length);
            foreach (var sid in new[] { admins, system })
                Assert.Contains(entries, rule => rule.IdentityReference == sid && rule.FileSystemRights == FileSystemRights.FullControl &&
                    !rule.IsInherited && rule.AccessControlType == AccessControlType.Allow);
            Assert.Equal(remove ? 0 : 1, login.List().Length);
        }
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("RemoteDesk-login-fixture-").FullName;
        public WindowsSshLogin Login => new(Path.Combine(Root, "isolated", "test_keys"), false);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
