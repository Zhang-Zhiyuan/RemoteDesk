using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

// Real RemoteDesk handshakes and encrypted records, entirely on ephemeral
// loopback sockets. The reviewer only counts calls. No SSH server or files.
public sealed class WindowsSshPairingTests
{
    private const string DeviceId = "140ec593-461e-43dc-a3c6-db5d72fb7392";
    private const string OtherDevice = "ae77909a-f3f4-4027-871f-056eb57411fb";
    private const string DeviceKey = "owned-pairing-fixture";
    private const string Nonce = "A3D570CB98E74675B1E75F88C91939B0";
    private static readonly WindowsSshPublicKey PublicKey = WindowsSshPublicKey.Parse(
        "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g fixture");

    private sealed class Reviewer
    {
        public int Reviews { get; private set; }
        public int Commits { get; private set; }
        public bool Decline { get; init; }
        public WindowsSshPairing.Request? Request { get; private set; }
        public WindowsSshPairing.Reply Result { get; init; } = new("paired", "owned_fixture", 2222);

        public Task<WindowsSshPairing.Commit?> Review(WindowsSshPairing.Request request, CancellationToken token)
        {
            Reviews++;
            Request = request;
            token.ThrowIfCancellationRequested();
            return Task.FromResult<WindowsSshPairing.Commit?>(Decline ? null : Commit);
        }

        private Task<WindowsSshPairing.Reply> Commit(CancellationToken token)
        {
            Commits++;
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Result);
        }
    }

    private sealed class Link(TcpClient client, TcpClient host) : IDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));
        private readonly SemaphoreSlim _writes = new(1, 1);
        public CancellationToken Token => _timeout.Token;
        public NetworkStream Client => client.GetStream();
        public NetworkStream Host => host.GetStream();
        public SecureSession ClientSession { get; private set; } = null!;
        public SecureSession HostSession { get; private set; } = null!;

        public static async Task<Link> OpenAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peer = new TcpClient { NoDelay = true };
            try
            {
                await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint, deadline.Token);
                var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
                accepted.NoDelay = true;
                return new Link(peer, accepted);
            }
            catch { peer.Dispose(); throw; }
        }

        public async Task AuthenticateAsync(bool pairing = true, bool attachment = false)
        {
            var server = Protocol.AuthenticateServerDetailedAsync(Host, DeviceKey, Token);
            ClientSession = await Protocol.AuthenticateClientAsync(Client, DeviceKey, Token,
                screenAttachment: attachment, sshPairing: pairing);
            var auth = await server;
            HostSession = Assert.IsType<SecureSession>(auth.Session);
            Assert.True(auth.IsAuthenticated);
            Assert.False(auth.IsIncomplete);
            Assert.Equal(pairing, auth.IsSshPairing);
            Assert.Equal(attachment, auth.IsScreenAttachment);
        }

        public Task ServeAsync(WindowsSshPairing.Review? review) =>
            WindowsSshPairing.ServeAsync(Host, HostSession, DeviceId, review, Token);

        public Task<WindowsSshPairing.Reply> ExchangeAsync(string? deviceId, Action<string> code) =>
            WindowsSshPairing.ExchangeAsync(Client, ClientSession, deviceId, PublicKey, code, Token);

        public Task SendAsync<T>(T content) =>
            Protocol.WriteMessageAsync(Client, MessageType.Control, JsonSerializer.SerializeToUtf8Bytes(content),
                ClientSession, _writes, Token);

        public void DisconnectClient() => client.Client.Shutdown(SocketShutdown.Send);
        public void Cancel() => _timeout.Cancel();

        public void Dispose()
        {
            _timeout.Cancel();
            client.Dispose();
            host.Dispose();
            ClientSession?.Dispose();
            HostSession?.Dispose();
            _writes.Dispose();
            _timeout.Dispose();
        }
    }

    [Theory]
    [InlineData(DeviceId)]
    [InlineData(null)] // Direct IP entry may not have a saved RemoteDesk device ID.
    public async Task BothScreensShowTheSameCodeAndOnlyTheReviewedKeyIsCommitted(string? expected)
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer();
        var serving = link.ServeAsync(reviewer.Review);
        var codes = new List<string>();
        var result = await link.ExchangeAsync(expected, codes.Add);
        await serving;
        Assert.Equal(reviewer.Result, result);
        Assert.Equal(1, reviewer.Reviews);
        Assert.Equal(1, reviewer.Commits);
        var request = Assert.IsType<WindowsSshPairing.Request>(reviewer.Request);
        Assert.Equal(PublicKey.Text, request.Key.Text);
        Assert.Equal(PublicKey.Fingerprint, request.Key.Fingerprint);
        Assert.Equal(request.Code, Assert.Single(codes));
        Assert.Matches("^[A-F0-9]{8}$", request.Code);
    }

    [Theory]
    [InlineData(OtherDevice, true, 0, "目标设备已变化")]
    [InlineData(DeviceId, false, 0, "未启用 Windows SSH")]
    [InlineData(DeviceId, true, 1, "未同意")]
    public async Task WrongDeviceDisabledOrDeclinedNeverCommits(string expected, bool enabled, int reviews, string reason)
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer { Decline = true };
        var serving = link.ServeAsync(enabled ? reviewer.Review : null);
        var failure = await Assert.ThrowsAsync<IOException>(() => link.ExchangeAsync(expected, _ => { }));
        await serving;
        Assert.Contains(reason, failure.Message);
        Assert.Equal(reviews, reviewer.Reviews);
        Assert.Equal(0, reviewer.Commits);
    }

    [Fact]
    public async Task MobileViewerCanReadFinalResultBeforeRelayCloses()
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer();
        var serving = link.ServeAsync(reviewer.Review);
        await link.SendAsync(new { DeviceId, Computer = "Android-QA", PublicKey = PublicKey.Text, Nonce, WaitForClose = true });
        var first = await Protocol.ReadMessageAsync(link.Client, link.ClientSession, link.Token);
        Assert.Equal("reviewed", JsonSerializer.Deserialize<WindowsSshPairing.Reply>(first.PayloadSpan)?.Status);
        await link.SendAsync(Nonce);
        var last = await Protocol.ReadMessageAsync(link.Client, link.ClientSession, link.Token);
        Assert.Equal(reviewer.Result, JsonSerializer.Deserialize<WindowsSshPairing.Reply>(last.PayloadSpan));
        Assert.False(serving.IsCompleted);
        link.DisconnectClient();
        await serving;
        Assert.Equal(1, reviewer.Commits);
    }

    [Fact]
    public async Task WrongDeviceKeyCannotAuthenticateForPairing()
    {
        using var link = await Link.OpenAsync();
        var server = Protocol.AuthenticateServerDetailedAsync(link.Host, DeviceKey, link.Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Protocol.AuthenticateClientAsync(link.Client, "wrong-fixture", link.Token, sshPairing: true));
        AssertRejected(await server);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("cancel")]
    [InlineData("wrong-nonce")]
    public async Task ApprovalIsNotACommitWithoutTheLiveClientsMatchingAcknowledgement(string action)
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer();
        var serving = link.ServeAsync(reviewer.Review);
        await link.SendAsync(new { DeviceId, Computer = "owned-client", PublicKey = PublicKey.Text, Nonce });
        var response = await Protocol.ReadMessageAsync(link.Client, link.ClientSession, link.Token);
        Assert.Equal(MessageType.Control, response.Type);
        Assert.Equal("reviewed", JsonSerializer.Deserialize<WindowsSshPairing.Reply>(response.PayloadSpan)?.Status);
        Assert.Equal(1, reviewer.Reviews);
        Assert.Equal(WindowsSshPairing.CodeFor(PublicKey, Nonce), reviewer.Request?.Code);
        Assert.Equal(0, reviewer.Commits);
        if (action == "disconnect")
        {
            link.DisconnectClient();
            await Assert.ThrowsAnyAsync<IOException>(() => serving);
        }
        else if (action == "cancel")
        {
            link.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => serving);
        }
        else
        {
            await link.SendAsync(new string('0', 32));
            await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        }
        Assert.Equal(0, reviewer.Commits);
    }

    [Theory]
    [InlineData("owned-client", "short", "")]
    [InlineData("invalid\nname", Nonce, "")]
    [InlineData("owned-client", Nonce, " unexpected-comment")]
    public async Task MalformedOrNonCanonicalOfferIsRejectedBeforeReview(string computer, string nonce, string suffix)
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer();
        var serving = link.ServeAsync(reviewer.Review);
        await link.SendAsync(new { DeviceId, Computer = computer, PublicKey = PublicKey.Text + suffix, Nonce = nonce });
        await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        Assert.Equal(0, reviewer.Reviews);
        Assert.Equal(0, reviewer.Commits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedOrOversizedMessageNeverEntersReview(bool oversized)
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer();
        var serving = link.ServeAsync(reviewer.Review);
        using var mutex = new SemaphoreSlim(1, 1);
        if (oversized)
            await link.SendAsync(new string('x', 24576));
        else
            await Protocol.WriteMessageAsync(link.Client, MessageType.Ping, ReadOnlyMemory<byte>.Empty,
                link.ClientSession, mutex, link.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        Assert.Equal(0, reviewer.Reviews);
        Assert.Equal(0, reviewer.Commits);
    }

    [Theory]
    [InlineData("failed", null, null)]
    [InlineData("paired", "-invalid", 22)]
    [InlineData("paired", "owned_fixture", 0)]
    [InlineData("paired", "owned_fixture", 65536)]
    public async Task InvalidCommitResultsDoNotReportSuccess(string status, string? username, int? port)
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var reviewer = new Reviewer { Result = new(status, username, port) };
        var serving = link.ServeAsync(reviewer.Review);
        await Assert.ThrowsAsync<IOException>(() => link.ExchangeAsync(DeviceId, _ => { }));
        await serving;
        Assert.Equal(1, reviewer.Reviews);
        Assert.Equal(1, reviewer.Commits);
    }

    [Fact]
    public async Task ClientDoesNotAcceptPairedResultWithoutReviewAndAcknowledgement()
    {
        using var link = await Link.OpenAsync();
        await link.AuthenticateAsync();
        var client = link.ExchangeAsync(DeviceId, _ => { });
        var offer = await Protocol.ReadMessageAsync(link.Host, link.HostSession, link.Token);
        Assert.Equal(MessageType.Control, offer.Type);
        using var mutex = new SemaphoreSlim(1, 1);
        await Protocol.WriteMessageAsync(link.Host, MessageType.Control,
            JsonSerializer.SerializeToUtf8Bytes(new WindowsSshPairing.Reply("paired", "owned_fixture", 2222)),
            link.HostSession, mutex, link.Token);
        await Assert.ThrowsAsync<IOException>(() => client);
    }

    [Theory]
    [InlineData("PAIR", "AUTH")]
    [InlineData("PAIR", "AUT2")]
    [InlineData("AUTH", "PAIR")]
    [InlineData("AUT2", "PAIR")]
    public async Task ChangingOnlyTheAuthenticationMarkerCannotChangeSessionPurpose(string original, string altered)
    {
        using var hostLink = await Link.OpenAsync();
        using var clientLink = await Link.OpenAsync();
        var token = hostLink.Token;
        var server = Protocol.AuthenticateServerDetailedAsync(hostLink.Host, DeviceKey, token);
        var client = Protocol.AuthenticateClientAsync(clientLink.Client, DeviceKey, token,
            screenAttachment: original == "AUT2", sshPairing: original == "PAIR");
        // Two isolated endpoints exchange the genuine challenge and proof.
        // Substitute just the session type on the intervening loopback link.
        var bytes = new byte[4 + 32];
        await hostLink.Client.ReadExactlyAsync(bytes, token);
        await clientLink.Host.WriteAsync(bytes, token);
        await clientLink.Host.ReadExactlyAsync(bytes, token);
        Assert.Equal(original, Encoding.ASCII.GetString(bytes, 0, 4));
        Encoding.ASCII.GetBytes(altered).CopyTo(bytes, 0);
        await hostLink.Client.WriteAsync(bytes, token);
        await hostLink.Client.ReadExactlyAsync(bytes.AsMemory(0, 1), token);
        await clientLink.Host.WriteAsync(bytes.AsMemory(0, 1), token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client);
        AssertRejected(await server);
    }

    private static void AssertRejected(ServerAuthenticationResult result)
    {
        using var unexpected = result.Session;
        Assert.False(result.IsAuthenticated);
        Assert.False(result.IsIncomplete);
        Assert.False(result.IsSshPairing);
        Assert.False(result.IsScreenAttachment);
    }

    [Fact]
    public async Task LegacyDesktopServerCannotReceiveAPairingSession()
    {
        using var link = await Link.OpenAsync();
        var server = Protocol.AuthenticateServerAsync(link.Host, DeviceKey, link.Token);
        using var client = await Protocol.AuthenticateClientAsync(link.Client, DeviceKey, link.Token, sshPairing: true);
        using var session = await server;
        Assert.Null(session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryDesktopAndSecondScreenStillExchangeEncryptedMessages(bool attachment)
    {
        using var link = await Link.OpenAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Protocol.AuthenticateClientAsync(
            link.Client, DeviceKey, link.Token, screenAttachment: true, sshPairing: true));
        await link.AuthenticateAsync(pairing: false, attachment: attachment);
        using var mutex = new SemaphoreSlim(1, 1);
        await Protocol.WriteMessageAsync(link.Client, MessageType.Ping, ReadOnlyMemory<byte>.Empty,
            link.ClientSession, mutex, link.Token);
        var ping = await Protocol.ReadMessageAsync(link.Host, link.HostSession, link.Token);
        Assert.Equal(MessageType.Ping, ping.Type);
        Assert.Equal(0, ping.PayloadLength);
    }
}
