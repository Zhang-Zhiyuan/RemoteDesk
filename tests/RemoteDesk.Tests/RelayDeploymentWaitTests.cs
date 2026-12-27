using System.Text.Json;
using Xunit;
using Result = RemoteDesk.RelayProvisioner.SshInputCommandResult;

namespace RemoteDesk.Tests;

public sealed class RelayDeploymentWaitTests
{
    private static readonly string Source = new('a', 64);
    private static readonly Result Busy = new(75, "", "REMOTEDESK_RELAY_BUSY session");
    private static readonly Result Success = new(0, "done", "");
    private static RelayDeploymentHealth Parse(object response) =>
        RelayDeploymentHealth.Parse(JsonSerializer.SerializeToElement(response));

    [Fact]
    public void TrustedHealthIsRequiredAndOnlyCountsAreRendered()
    {
        Assert.False(Parse(new { ok = true, busy = false, serverSourceSha256 = Source }).Busy);
        var status = Parse(new { ok = true, busy = false, serverSourceSha256 = Source,
            activity = new { ssh = 2, desktop = 1, downloads = 1, pairing = 3, extra = "private" } });
        Assert.True(status.Busy);
        Assert.Equal("桌面 1 · SSH 2 · 配对 3 · 下载 1", status.Activity);
        Assert.Throws<RelayProtocolException>(() => Parse(new { ok = true, serverSourceSha256 = Source }));
        Assert.Throws<RelayProtocolException>(() => Parse(new { ok = true, busy = "false", serverSourceSha256 = Source }));
        Assert.Throws<RelayProtocolException>(() => Parse(new { ok = true, busy = false, serverSourceSha256 = new string('x', 64) }));
        Assert.Throws<RelayProtocolException>(() => Parse(new { ok = false, busy = false, serverSourceSha256 = Source }));
    }

    [Fact]
    public async Task StableIdleIsRequiredAgainAfterATransferWinsTheLock()
    {
        using var timeout = new CancellationTokenSource();
        var signals = new Queue<bool>([true, false, true, false, false, false, false]);
        var delays = new List<int>();
        var monitor = new RelayDeploymentWait(TimeProvider.System, (span, _) =>
        {
            delays.Add((int)span.TotalSeconds);
            return Task.CompletedTask;
        });
        int attempts = 0;
        var result = await RelayProvisioner.ExecuteWhenIdleAsync(
            _ => Task.FromResult(++attempts < 3 ? Busy : Success),
            (_, token) => monitor.WaitAsync(
                _ => Task.FromResult(new RelayDeploymentHealth(signals.Dequeue(), Source, "")),
                () => false, _ => { }, token),
            () => true, timeout);
        Assert.Equal(Success, result);
        Assert.Equal(3, attempts);
        Assert.Empty(signals);
        Assert.Equal([15, 3, 15, 3, 3], delays);
    }

    [Fact]
    public async Task CancellationDuringLastProbePreventsActivation()
    {
        using var timeout = new CancellationTokenSource();
        var monitor = new RelayDeploymentWait(TimeProvider.System, (_, _) => Task.CompletedTask);
        int attempts = 0, probes = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RelayProvisioner.ExecuteWhenIdleAsync(
            _ => Task.FromResult(++attempts == 1 ? Busy : Success),
            (_, token) => monitor.WaitAsync(_ =>
            {
                if (++probes == 2) timeout.Cancel();
                return Task.FromResult(new RelayDeploymentHealth(false, Source, ""));
            }, () => false, _ => { }, token), () => true, timeout));
        Assert.Equal(1, attempts);
        Assert.Equal(2, probes);
    }

    private sealed class Clock : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public async Task DeadlineSurvivesReentryAndSlowHealthReplies()
    {
        var clock = new Clock();
        var monitor = new RelayDeploymentWait(clock, (_, _) => Task.CompletedTask);
        Task<RelayDeploymentHealth> Read(CancellationToken _) => Task.FromResult(new RelayDeploymentHealth(false, Source, ""));
        await monitor.WaitAsync(Read, () => false, _ => { }, default);
        clock.Seconds = 7199;
        await Assert.ThrowsAsync<TimeoutException>(() => monitor.WaitAsync(token =>
        {
            clock.Seconds += 2;
            return Read(token);
        }, () => false, _ => { }, default));
    }

    [Fact]
    public async Task LocalUseAndChangedIdentityPreventActivation()
    {
        int checks = 0;
        var monitor = new RelayDeploymentWait(TimeProvider.System, (_, _) => Task.CompletedTask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => monitor.WaitAsync(
            _ => Task.FromResult(new RelayDeploymentHealth(false, ++checks < 4 ? Source : new string('b', 64), "")),
            () => checks == 2, _ => { }, default));
        Assert.Equal(4, checks);
    }

    [Theory]
    [InlineData(1, "REMOTEDESK_RELAY_BUSY session")]
    [InlineData(73, "REMOTEDESK_RELAY_LOCKED installer")]
    [InlineData(75, "unrelated")]
    [InlineData(-1, "disconnected")]
    public async Task NoReplayOnUncertainResults(int code, string message)
    {
        using var timeout = new CancellationTokenSource();
        var failure = new Result(code, "", message);
        Assert.Equal(failure, await RelayProvisioner.ExecuteWhenIdleAsync(_ => Task.FromResult(failure),
            (_, _) => throw new Exception("unexpected retry"), () => true, timeout));
    }

    [Fact]
    public async Task LostAdminSessionDoesNotReauthenticateOrResend()
    {
        using var timeout = new CancellationTokenSource();
        int attempts = 0;
        bool connected = true;
        await Assert.ThrowsAsync<IOException>(() => RelayProvisioner.ExecuteWhenIdleAsync(
            _ => Task.FromResult(++attempts == 1 ? Busy : Success),
            (_, _) => { connected = false; return Task.CompletedTask; }, () => connected, timeout));
        Assert.Equal(1, attempts);
        Assert.DoesNotContain("--wait-idle", RelayProvisioner.BuildInstallCommand(
            $"/tmp/remotedesk-relay-{Guid.NewGuid():N}", false, waitOnServer: false));
    }
}
