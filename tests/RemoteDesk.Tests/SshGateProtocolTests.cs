using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class SshGateProtocolTests
{
    private const string Id = "01234567-89ab-cdef-0123-456789abcdef";

    [Fact]
    public void HostDigestUsesOnlyAnEd25519PublicFileAndMatchesLinuxVector()
    {
        byte[] bytes = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        byte[] payload = SshGateProtocol.ReviewResponse("test-device-key", Id, [.. bytes, .. bytes], bytes);
        Assert.Equal(5, payload[0]);
        Assert.Equal(bytes, payload[1..33]);
        Assert.Equal("93472314ab636e32b2823b2676ce4458e1748f41bca255ddceee09c8a4d50038",
            Convert.ToHexString(payload[33..]).ToLowerInvariant());
        string path = Path.GetTempFileName();
        try
        {
            Assert.Null(SshGateProtocol.ReadHostDigest(path));
            byte[] blob = [.. "\0\0\0\vssh-ed25519\0\0\0 "u8, .. bytes];
            string pub = "ssh-ed25519 " + Convert.ToBase64String(blob) + " test";
            File.WriteAllText(path, pub);
            Assert.Equal(SHA256.HashData(blob), SshGateProtocol.ReadHostDigest(path));
            File.WriteAllText(path, pub.Replace("ssh-ed25519", "ssh-rsa"));
            Assert.Null(SshGateProtocol.ReadHostDigest(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("new")]
    [InlineData("old-client")]
    [InlineData("old-host")]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("replay")]
    [InlineData("wrong-device")]
    [InlineData("downgrade")]
    public async Task ReviewIsOptionalFreshAndCannotConsumeSshBytes(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var host = await listener.AcceptTcpClientAsync(timeout.Token);
        byte[]? challenge = null;
        string? result = null;
        byte[] digest = RandomNumberGenerator.GetBytes(32);
        var handshake = SshGateProtocol.AuthenticateServerAsync(host.GetStream(), "key", Id, timeout.Token,
            reviewRequest: mode == "old-host" ? null : value => challenge = value);
        var authentication = SshGateProtocol.OpenClientTransportAsync(client.GetStream(), "key", Id, false, timeout.Token,
            mode == "old-client" ? null : value => result = value);
        Assert.True(await handshake);
        Assert.Equal(mode is "old-host" or "old-client", challenge == null);
        if (mode == "replay") challenge![32] ^= 1;
        byte[] reply = challenge == null || mode == "downgrade" ? [1] : SshGateProtocol.ReviewResponse("key",
            mode == "wrong-device" ? Guid.NewGuid().ToString() : Id, challenge, mode == "missing" ? null : digest);
        if (mode == "changed") reply[1] ^= 1;
        await host.GetStream().WriteAsync(reply, timeout.Token);
        await host.GetStream().WriteAsync("SSH-"u8.ToArray(), timeout.Token);
        if (mode is "changed" or "replay" or "wrong-device" or "downgrade")
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => authentication);
            Assert.Null(result);
            return;
        }
        Assert.Null(await authentication);
        Assert.Equal(mode == "new" ? "SHA256:" + Convert.ToBase64String(digest).TrimEnd('=') : null, result);
        byte[] banner = new byte[4];
        await client.GetStream().ReadExactlyAsync(banner, timeout.Token);
        Assert.Equal("SSH-"u8.ToArray(), banner);
    }

    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.31.1.2", true)]
    [InlineData("192.168.0.1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("::1", false)]
    public void SshShortcutOnlyConsidersPrivateIpv4(string address, bool expected) =>
        Assert.Equal(expected, SshLanRoute.IsPrivateAddress(IPAddress.Parse(address).GetAddressBytes()));

    [Fact]
    public async Task UnverifiedOfferKeepsTheOriginalStreamAndItsFirstSshBytes()
    {
        byte[] nonce = "RDLAN1\0\0"u8.ToArray().Concat(RandomNumberGenerator.GetBytes(24)).ToArray();
        byte[] invalidOffer = new byte[SshLanRoute.OfferSize];
        invalidOffer[0] = 10;
        invalidOffer[4] = 128;
        using var stream = new ScriptedStream("RDS1"u8.ToArray().Concat(nonce)
            .Concat(Encoding.ASCII.GetBytes(Id)).Concat(SshGateProtocol.ComputeProof("key", "server", Id, nonce))
            .Append((byte)4).Concat(invalidOffer).Concat("SSH-"u8.ToArray()).ToArray());
        Assert.Null(await SshGateProtocol.OpenClientTransportAsync(stream, "key", Id, true, CancellationToken.None));
        Assert.Equal(SshGateProtocol.ComputeProof("key", "client-lan", Id, nonce).Append((byte)0), stream.Written.ToArray());
        byte[] banner = new byte[4];
        await stream.ReadExactlyAsync(banner);
        Assert.Equal("SSH-"u8.ToArray(), banner);
    }

    [Theory]
    [InlineData("server", "1f3698cd93105499cee01ff797ef4a2e5b67f88602361194c42e7e818003d145")]
    [InlineData("client", "2cd865b69b18ae31b0848a8cf9d76c5ce72a013a2844355f8514bfbeca4da792")]
    public void SharedCrossPlatformProofVector(string role, string expected) =>
        Assert.Equal(expected, Convert.ToHexString(SshGateProtocol.ComputeProof("test-device-key", role, Id,
            Enumerable.Range(0, 32).Select(i => (byte)i).ToArray())).ToLowerInvariant());

    [Fact]
    public void ProofBindsRoleDeviceNonceAndDoesNotReuseDesktopProof()
    {
        byte[] nonce = new byte[32];
        byte[] proof = SshGateProtocol.ComputeProof("key", "server", Id, nonce);
        Assert.NotEqual(proof, SshGateProtocol.ComputeProof("key", "client", Id, nonce));
        Assert.NotEqual(proof, SshGateProtocol.ComputeProof("key", "server", Guid.NewGuid().ToString("D"), nonce));
        Assert.NotEqual(proof, SshGateProtocol.ComputeProof("key", "server", Id, RandomNumberGenerator.GetBytes(32)));
        Assert.NotEqual(proof, HMACSHA256.HashData(SHA256.HashData("key"u8), nonce));
    }

    [Fact]
    public async Task ServerRejectsReflectedServerProof()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
        using var host = await listener.AcceptTcpClientAsync(timeout.Token);
        Task<bool> authentication = SshGateProtocol.AuthenticateServerAsync(host.GetStream(), "key", Id, timeout.Token);
        byte[] challenge = new byte[SshGateProtocol.ChallengeLength];
        await client.GetStream().ReadExactlyAsync(challenge, timeout.Token);
        await client.GetStream().WriteAsync(challenge.AsMemory(72, 32), timeout.Token);
        Assert.False(await authentication);
        byte[] status = new byte[1];
        await client.GetStream().ReadExactlyAsync(status, timeout.Token);
        Assert.Equal(0, status[0]);
    }

    [Theory]
    [InlineData(0, typeof(UnauthorizedAccessException))]
    [InlineData(2, typeof(IOException))]
    [InlineData(26, typeof(IOException))]
    [InlineData(29, typeof(IOException))]
    [InlineData(31, typeof(IOException))]
    [InlineData(32, typeof(IOException))]
    [InlineData(7, typeof(InvalidDataException))]
    public async Task ClientExplainsFailureWithoutStartingSsh(int status, Type expected)
    {
        byte[] nonce = new byte[32];
        using var stream = new ScriptedStream("RDS1"u8.ToArray().Concat(nonce)
            .Concat(Encoding.ASCII.GetBytes(Id)).Concat(SshGateProtocol.ComputeProof("key", "server", Id, nonce))
            .Append((byte)status).ToArray());
        Exception? error = await Record.ExceptionAsync(() => SshGateProtocol.AuthenticateClientAsync(stream, "key", Id, CancellationToken.None));
        Assert.IsType(expected, error);
        Assert.Equal(32, stream.Written.Length);
    }

    [Theory]
    [InlineData(0, "READY", 0)]
    [InlineData(0, "DISABLED", 21)]
    [InlineData(0, "INSTALL_FAILED 0x800F0954", 26)]
    [InlineData(0, "RESTART_NEEDED", 27)]
    [InlineData(0, "PORT_BUSY", 29)]
    [InlineData(0, "CUSTOM_SERVICE", 30)]
    [InlineData(0, "ADMIN_REQUIRED", 31)]
    [InlineData(0, "NO_SERVICE", 32)]
    [InlineData(0, "MISSING_BINARY", 30)]
    [InlineData(0, "STATE_UNKNOWN", 23)]
    [InlineData(1, "READY", 28)]
    [InlineData(0, "", 28)]
    public void PreparationResultIsAvailableToTheHostAndGate(int exitCode, string marker, byte expected)
    {
        var result = WindowsSshService.ParsePreparation(exitCode, marker);
        Assert.Equal(expected, result.Reason);
        if (expected == 26) Assert.Contains("0x800F0954", result.Message);
    }

    [Fact]
    public void StartupReportsTheServiceExitCodeAndTheCorrectWindowsPage()
    {
        Assert.Contains("1067", WindowsSshService.ParsePreparation(0, "START_FAILED 1053 1067").Message);
        Assert.Contains("公网中继 → 本机 SSH", SshGateProtocol.NativeServiceFailure(21));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WrongKeyOrIdentityNeverSendsClientProof(bool wrongKey)
    {
        byte[] nonce = new byte[32];
        using var stream = new ScriptedStream("RDS1"u8.ToArray().Concat(nonce)
            .Concat(Encoding.ASCII.GetBytes(Id)).Concat(SshGateProtocol.ComputeProof("key", "server", Id, nonce)).ToArray());
        await Assert.ThrowsAnyAsync<Exception>(() => SshGateProtocol.AuthenticateClientAsync(stream,
            wrongKey ? "wrong" : "key", wrongKey ? Id : Guid.NewGuid().ToString("D"), CancellationToken.None));
        Assert.Empty(stream.Written.ToArray());
    }

    [Theory]
    [InlineData("{\"ok\":true,\"type\":\"paired\"}")]
    [InlineData("{\"ok\":true,\"type\":\"paired\",\"service\":\"desktop\"}")]
    [InlineData("{\"ok\":true,\"type\":false,\"service\":\"ssh\"}")]
    public void NoImplicitDesktopOrLegacyPairFallback(string value)
    {
        using var document = JsonDocument.Parse(value);
        Assert.Throws<InvalidDataException>(() => SshRelayClient.EnsureSshPair(document.RootElement));
    }

    [Fact]
    public void DisabledHostDefaultsAndSecretsAreRedacted()
    {
        Assert.False(RelaySshHostOptions.Disabled.IsAvailable);
        Assert.False(new RelaySshHostOptions(true, 0, "key").IsAvailable);
        Assert.False(new RelaySshHostOptions(true, 22, "").IsAvailable);
        Assert.DoesNotContain("device-secret", new RelaySshHostOptions(true, 22, "device-secret").ToString());
    }

    private sealed class ScriptedStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _input = new(bytes);
        internal MemoryStream Written { get; } = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => _input.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => Written.WriteAsync(buffer, token);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { _input.Dispose(); Written.Dispose(); } base.Dispose(disposing); }
    }
}
