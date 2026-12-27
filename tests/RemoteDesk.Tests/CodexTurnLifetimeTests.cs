using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class CodexTurnLifetimeTests
{
    private static void Start(CodexTurnLifetime state) => state.Sending(JsonSerializer.SerializeToElement(
        new { method = "turn/start", id = 4, @params = new { threadId = "t" } }));

    private static void Send(CodexTurnLifetime state, object msg)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(msg);
        foreach (byte b in data) state.Read([b]);
        state.Read("\r\n"u8);
    }

    private static void Complete(CodexTurnLifetime state, string id) => Send(state,
        new { method = "turn/completed", @params = new { threadId = "t", turn = new { id } } });

    private static void Confirm(CodexTurnLifetime state) => Send(state,
        new { id = 4, result = new { turn = new { id = "ours", status = "inProgress" } } });

    [Fact]
    public void OnlyOurActiveTurnKeepsLegacySshOpen()
    {
        var state = new CodexTurnLifetime();
        Send(state, new { method = "turn/started", @params = new { threadId = "t", turn = new { id = "ide" } } });
        Assert.False(state.KeepAlive(TimeSpan.Zero));
        Start(state);
        Assert.True(state.KeepAlive(TimeSpan.FromSeconds(12)));
        Assert.False(state.KeepAlive(TimeSpan.FromSeconds(16)));
        Confirm(state);
        Complete(state, "ide");
        state.Read(new byte[300000]);
        state.Read("\n"u8);
        Assert.True(state.KeepAlive(TimeSpan.FromHours(5)));
        Assert.False(state.KeepAlive(TimeSpan.FromHours(6)));
        Complete(state, "ours");
        Assert.False(state.KeepAlive(TimeSpan.Zero));
    }

    [Fact]
    public void CompletingOneThreadDoesNotDropOtherRunningTurns()
    {
        var state = new CodexTurnLifetime();
        Start(state);
        state.Sending(JsonSerializer.SerializeToElement(
            new { method = "turn/start", id = 5, @params = new { threadId = "background" } }));
        Send(state, new { id = 5, result = new { turn = new { id = "ours", status = "inProgress" } } });
        Confirm(state);
        Complete(state, "ours");
        Assert.True(state.KeepAlive(TimeSpan.FromMinutes(10)));
        Send(state, new { method = "turn/completed", @params = new { threadId = "background", turn = new { id = "ours" } } });
        Assert.False(state.KeepAlive(TimeSpan.Zero));
    }

    [Fact]
    public void SameThreadNotificationCannotConsumeAnUnansweredStart()
    {
        var state = new CodexTurnLifetime();
        Start(state);
        Send(state, new { method = "turn/started", @params = new { threadId = "t", turn = new { id = "earlier" } } });
        Complete(state, "earlier");
        Assert.True(state.KeepAlive(TimeSpan.Zero));
        Assert.False(state.KeepAlive(TimeSpan.FromSeconds(16)));
        Confirm(state);
        Assert.True(state.KeepAlive(TimeSpan.FromMinutes(1)));
        Complete(state, "ours");
        Assert.False(state.KeepAlive(TimeSpan.Zero));
    }

    [Fact]
    public void FailureEarlyCompletionOrRemoteSupervisionCannotLeakSsh()
    {
        var state = new CodexTurnLifetime();
        Start(state);
        Send(state, new { id = 4, error = new { code = -1 } });
        Assert.False(state.KeepAlive(TimeSpan.Zero));
        Start(state);
        Complete(state, "ours");
        Confirm(state);
        Assert.False(state.KeepAlive(TimeSpan.Zero));
        state.Read("RD-CODEX-STD"u8);
        state.Read("IO/2\r\n"u8);
        Start(state);
        Confirm(state);
        Assert.False(state.KeepAlive(TimeSpan.Zero));
    }
}
