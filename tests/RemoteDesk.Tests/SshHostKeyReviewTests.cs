using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class SshHostKeyReviewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rd-known-hosts-").FullName;
    private readonly string _device = Guid.NewGuid().ToString();
    private const string RelayPin = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private string PathToHosts => Path.Combine(_dir, "known_hosts");
    private string Alias => SshTerminalLauncher.HostKeyAlias(RelayPin, _device);
    private static byte[] Key() => [.. "\0\0\0\vssh-ed25519\0\0\0 "u8, .. RandomNumberGenerator.GetBytes(32)];
    private Task<SshHostKeyReview> Read(byte[] offered) =>
        SshHostKeyReview.ReadAsync(PathToHosts, RelayPin, _device, offered, CancellationToken.None);

    [Fact]
    public async Task DeviceProofMustMatchAndFullKeygenLineIsAcceptedOnlyAfterReview()
    {
        var original = Alias + " ssh-ed25519 " + Convert.ToBase64String(Key()) + "\n";
        File.WriteAllText(PathToHosts, original);
        var review = await Read(Key());
        Assert.False(review.MatchesDevice(null));
        Assert.Throws<InvalidDataException>(() => review.MatchesDevice("SHA256:" + new string('a', 43)));
        Assert.True(review.MatchesDevice(review.Fingerprint));
        Assert.False(await SshHostKeyReview.HasSavedFingerprintAsync(PathToHosts, Alias, review.Fingerprint, default));
        string line = "256 " + review.Fingerprint + " root@test (ED25519)";
        foreach (var bad in new[] { line + "\n" + line, line.Replace("ED25519", "RSA"), "text " + review.Fingerprint })
            Assert.Throws<InvalidDataException>(() => review.Confirm(bad));
        Assert.Equal(original, File.ReadAllText(PathToHosts));
        review.Confirm(line + "\r\n");
        Assert.True(await SshHostKeyReview.HasSavedFingerprintAsync(PathToHosts, Alias, review.Fingerprint, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyVerifiedTargetIsChangedAndSecondReadRecognizesIt(bool hashed)
    {
        string entryHost = Alias;
        if (hashed)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(20);
            entryHost = "|1|" + Convert.ToBase64String(salt) + "|" +
                Convert.ToBase64String(HMACSHA1.HashData(salt, Encoding.ASCII.GetBytes(Alias)));
        }
        string other = "other ssh-ed25519 " + Convert.ToBase64String(Key()) + " 保留备注\r\n";
        string before = other + entryHost + " ssh-ed25519 " + Convert.ToBase64String(Key()) + "\n";
        File.WriteAllText(PathToHosts, before);
        byte[] offered = Key();
        var review = await Read(offered);
        Assert.True(review.HasPreviousEd25519); Assert.False(review.AlreadyTrusted);
        Assert.Throws<InvalidDataException>(() => review.Confirm("SHA256:unknown"));
        Assert.Equal(before, File.ReadAllText(PathToHosts));
        review.Confirm("SHA256:" + Convert.ToBase64String(SHA256.HashData(offered)).TrimEnd('='));
        string changed = other + entryHost + " ssh-ed25519 " + Convert.ToBase64String(offered) + "\n";
        Assert.Equal(changed, File.ReadAllText(PathToHosts));
        var again = await Read(offered);
        Assert.True(again.AlreadyTrusted);
        again.Confirm(again.Fingerprint);
        Assert.Equal(changed, File.ReadAllText(PathToHosts));
    }

    [Theory]
    [InlineData("@revoked ")]
    [InlineData("@cert-authority ")]
    [InlineData("another,")]
    [InlineData("*")]
    public async Task SharedAndPolicyEntriesArePreserved(string prefix)
    {
        string before = prefix + Alias + " ssh-ed25519 " + Convert.ToBase64String(Key()) + "\n";
        File.WriteAllText(PathToHosts, before);
        await Assert.ThrowsAsync<IOException>(() => Read(Key()));
        Assert.Equal(before, File.ReadAllText(PathToHosts));
    }

    [Fact]
    public async Task FirstUseAndRecheckAfterConcurrentChange()
    {
        var review = await Read(Key());
        Assert.False(review.HasPreviousEd25519);
        File.WriteAllText(PathToHosts, "# concurrently created\n");
        Assert.Throws<IOException>(() => review.Confirm(review.Fingerprint));
        Assert.Equal("# concurrently created\n", File.ReadAllText(PathToHosts));
        review = await Read(Key());
        review.Confirm(review.Fingerprint);
        Assert.StartsWith("# concurrently created\n" + Alias, File.ReadAllText(PathToHosts));
    }
    [Fact]
    public async Task EnrollingAnotherAlgorithmDoesNotReportRotationOrRemoveExistingKeys()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = ec.ExportParameters(false).Q;
        byte[] ecdsa = [0, 0, 0, 19, .. "ecdsa-sha2-nistp256"u8, 0, 0, 0, 8, .. "nistp256"u8];
        string other = Alias + " ecdsa-sha2-nistp256 " + Convert.ToBase64String(
            [.. ecdsa, 0, 0, 0, 65, 4, .. point.X!, .. point.Y!]) + "\n";
        File.WriteAllText(PathToHosts, other);
        var review = await Read(Key());
        Assert.False(review.HasPreviousEd25519);
        review.Confirm(review.Fingerprint);
        Assert.StartsWith(other + Alias + " ssh-ed25519 ", File.ReadAllText(PathToHosts));
    }
    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
