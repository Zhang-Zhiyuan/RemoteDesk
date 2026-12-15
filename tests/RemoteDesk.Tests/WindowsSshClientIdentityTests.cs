using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class WindowsSshClientIdentityTests
{
    private const string Ed = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g";
    private sealed class Fixture : IDisposable
    {
        public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("RemoteDesk-key-test-").FullName;
        public string FilePath(string name) => Path.Combine(DirectoryPath, name);
        public Task<WindowsSshPublicKey> Prepare(string? path = null, CancellationToken token = default) =>
            WindowsSshClientIdentity.PrepareInDirectoryAsync(DirectoryPath, path, token);
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    [Fact]
    public async Task OnlyReadsExplicitPublicCompanionEvenWhenPrivateFileCannotBeOpened()
    {
        using var f = new Fixture();
        var path = f.FilePath("测试 SSH key");
        File.WriteAllText(path + ".pub", Ed + " synthetic test");
        File.WriteAllText(f.FilePath("id_ed25519.pub"), "invalid");
        using var locked = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        locked.WriteByte(1); locked.Flush();
        Assert.Equal(Ed, (await f.Prepare(path)).Text);
        Assert.Equal(3, Directory.GetFiles(f.DirectoryPath).Length);
    }

    [Fact]
    public async Task PrefersFirstExistingDefaultAndNeverSubstitutesForExplicitPath()
    {
        using var f = new Fixture();
        var path = f.FilePath("id_ed25519");
        File.WriteAllText(path, "fixture");
        File.WriteAllText(path + ".pub", Ed);
        File.WriteAllText(f.FilePath("id_rsa.pub"), "unrelated");
        Assert.Equal(Ed, (await f.Prepare()).Text);
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(f.FilePath("missing")));
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(path + ".pub"));
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(path + ":alternate"));
        await Assert.ThrowsAsync<IOException>(() => f.Prepare("relative"));
        await Assert.ThrowsAsync<IOException>(() => f.Prepare(@"\\example.invalid\unused\identity"));
    }

    [Theory]
    [InlineData("id_ed25519")]
    [InlineData("id_ecdsa.pub")]
    [InlineData("id_rsa")]
    [InlineData("id_ed25519.pub")]
    public async Task IncompleteDefaultPreventsGeneration(string orphan)
    {
        using var f = new Fixture();
        string path = f.FilePath(orphan);
        File.WriteAllText(path, "untouched");
        var error = await Assert.ThrowsAsync<IOException>(() => f.Prepare());
        Assert.Contains(".pub", error.Message);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(f.DirectoryPath)));
        Assert.Equal("untouched", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("id_ed25519", "malformed")]
    [InlineData("id_ecdsa", Ed)]
    [InlineData("id_rsa", Ed)]
    public async Task MalformedAndMismatchedPublicFilesDoNotTriggerGeneration(string name, string value)
    {
        using var f = new Fixture();
        File.WriteAllText(f.FilePath(name), "placeholder");
        File.WriteAllText(f.FilePath(name + ".pub"), value);
        await Assert.ThrowsAsync<IOException>(() => f.Prepare());
        Assert.Equal(2, Directory.GetFiles(f.DirectoryPath).Length);
        Assert.Equal(value, File.ReadAllText(f.FilePath(name + ".pub")));
    }

    [Fact]
    public async Task EmptyPrivateFileIsNotAUsablePairAndCannotBeReplaced()
    {
        using var f = new Fixture();
        var path = f.FilePath("id_ed25519");
        File.WriteAllText(path, "");
        File.WriteAllText(path + ".pub", Ed);
        await Assert.ThrowsAsync<IOException>(() => f.Prepare());
        Assert.Equal(0, new FileInfo(path).Length);
        Assert.Equal(Ed, File.ReadAllText(path + ".pub"));
    }

    [Fact]
    public async Task CancelledAndConcurrentCreatorsLeaveNoKeys()
    {
        using var f = new Fixture();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Prepare(token: new CancellationToken(true)));
        Assert.Empty(Directory.GetFileSystemEntries(f.DirectoryPath));
        string path = f.FilePath(".remotedesk-keygen.lock");
        File.WriteAllText(path, "fixture");
        await Assert.ThrowsAnyAsync<IOException>(() => f.Prepare());
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(f.DirectoryPath)));
        Assert.Equal("fixture", File.ReadAllText(path));
    }

    [Fact]
    public async Task RejectsSymlinksToPrivatePublicOrDirectoryWhenPermittedByWindows()
    {
        using var f = new Fixture();
        string path = f.FilePath("id_ed25519");
        string target = f.FilePath("sample");
        File.WriteAllText(target, "fixture");
        File.WriteAllText(target + ".pub", Ed);
        try { File.CreateSymbolicLink(path, target); }
        catch (IOException e) when ((e.HResult & 0xffff) == 1314) { return; }
        catch (UnauthorizedAccessException) { return; }
        File.WriteAllText(path + ".pub", Ed);
        await Assert.ThrowsAsync<IOException>(() => f.Prepare());
        File.Delete(path); File.Delete(path + ".pub");
        File.WriteAllText(path, "fixture");
        File.CreateSymbolicLink(path + ".pub", target + ".pub");
        await Assert.ThrowsAsync<IOException>(() => f.Prepare());
        using var outside = new Fixture();
        Directory.CreateSymbolicLink(f.FilePath("linked"), outside.DirectoryPath);
        await Assert.ThrowsAsync<IOException>(() => WindowsSshClientIdentity.PrepareInDirectoryAsync(
            f.FilePath("linked"), null, CancellationToken.None));
        Assert.Empty(Directory.GetFileSystemEntries(outside.DirectoryPath));
    }

    [Fact]
    public async Task RelayPairingIgnoresBrokenUserFilesAndKeepsSeparateIdentitiesPerHostAndRelay()
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe"))) return;
        using var f = new Fixture();
        string external = f.FilePath("id_ed25519.pub");
        File.WriteAllText(external, "untouched");
        string first = Guid.NewGuid().ToString(), second = Guid.NewGuid().ToString();
        string Folder(char pin, string device) => WindowsSshClientIdentity.PairingDirectory(new string(pin, 64), device, f.DirectoryPath);
        var pair = await WindowsSshClientIdentity.PreparePairingAsync(Folder('a', first), default);
        var same = await WindowsSshClientIdentity.PreparePairingAsync(Folder('A', first), default);
        var other = await WindowsSshClientIdentity.PreparePairingAsync(Folder('a', second), default);
        Assert.Equal(pair.Key.Text, same.Key.Text);
        Assert.Equal(pair.Path, same.Path);
        Assert.NotEqual(pair.Key.Fingerprint, other.Key.Fingerprint);
        Assert.NotEqual(Folder('b', first), Folder('a', first));
        Assert.Equal(pair.Key.Text, WindowsSshPublicKey.ReadPublicFile(pair.Path + ".pub").Text);
        File.Copy(other.Path + ".pub", pair.Path + ".pub", overwrite: true);
        var repaired = await WindowsSshClientIdentity.PreparePairingAsync(Folder('a', first), default);
        Assert.NotEqual(pair.Path, repaired.Path);
        Assert.NotEqual(other.Key.Text, repaired.Key.Text);
        Assert.NotEqual(pair.Key.Text, repaired.Key.Text);
        Assert.Equal(other.Key.Text, WindowsSshPublicKey.ReadPublicFile(pair.Path + ".pub").Text);
        Assert.Equal(repaired.Path, (await WindowsSshClientIdentity.PreparePairingAsync(Folder('a', first), default)).Path);
        Assert.Equal("untouched", File.ReadAllText(external));
        Assert.False(File.Exists(f.FilePath("id_ed25519")));
    }

    [Fact]
    public async Task SystemKeygenCreatesOneReusableEd25519PairWithOwnerOnlyPrivateAcl()
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-keygen.exe"))) return;
        using var f = new Fixture();
        string folder = f.FilePath("测试 目录");
        var key = await WindowsSshClientIdentity.PrepareInDirectoryAsync(folder, null, CancellationToken.None);
        Assert.StartsWith("ssh-ed25519 ", key.Text);
        var path = Path.Combine(folder, "id_ed25519");
        Assert.Equal(key.Text, WindowsSshPublicKey.ReadPublicFile(path + ".pub").Text);
        Assert.True(new FileInfo(path).Length > 0);
        var acl = new FileInfo(path).GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(identity.User, acl.GetOwner(typeof(SecurityIdentifier)));
        var rule = Assert.Single(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.False(rule.IsInherited);
        var again = await WindowsSshClientIdentity.PrepareInDirectoryAsync(folder, null, CancellationToken.None);
        Assert.Equal(key.Fingerprint, again.Fingerprint);
        Assert.Equal(2, Directory.GetFileSystemEntries(folder).Length);
    }
}
