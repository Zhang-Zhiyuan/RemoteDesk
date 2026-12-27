using System.Text;
using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class CodexRequestTests
{
    private const string Read = "account/rateLimits/read";
    private const string Consume = "account/rateLimitResetCredit/consume";
    private const string Key = "f445392d-851c-4c9e-8c43-cf74f0220953";

    // Exercise the same protocol as the proxy without starting SSH or Codex.
    private static readonly Dictionary<string, string[]> Methods = JsonSerializer.Deserialize<Dictionary<string, string[]>>(
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "codex-protocol.json")))!;

    private static bool AcceptRaw(string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        using var doc = JsonDocument.Parse(bytes);
        return CodexRequest.Allowed(doc.RootElement, bytes.Length, Methods);
    }

    private static bool Accept(object request) => AcceptRaw(JsonSerializer.Serialize(request));

    private static bool ConsumeWith(object args) => Accept(new { id = 1, method = Consume, @params = args });

    [Fact]
    public void AllowsReadsAndBothConfirmedConsumptionForms()
    {
        Assert.True(Accept(new { id = 9007199254740991L, method = Read, @params = new { } }));
        Assert.True(ConsumeWith(new { idempotencyKey = Key }));
        Assert.True(ConsumeWith(new { idempotencyKey = Key, creditId = "卡/😀:+=" }));
        Assert.True(ConsumeWith(new { idempotencyKey = Key, creditId = new string('a', 512) }));
    }

    [Fact]
    public void KeepsOrdinaryNotificationsHistoryReadsAndApprovalRepliesWorking()
    {
        Assert.True(Accept(new { method = "initialized", @params = new { } }));
        Assert.True(Accept(new { id = 2, method = "thread/list", @params = new { limit = 20 } }));
        Assert.True(Accept(new { id = "approval", result = new { decision = "decline" } }));
        Assert.False(Accept(new { id = 3, method = "account/read", @params = new { } }));
    }

    [Fact]
    public void RequiresAcknowledgedRequestsWithExactlyTheExpectedFields()
    {
        foreach (string method in new[] { Read, Consume })
        {
            object args = method == Read ? new { } : new { idempotencyKey = Key };
            Assert.False(Accept(new { method, @params = args }));
            Assert.False(Accept(new { method, id = 1, @params = args, extra = true }));
            foreach (object? id in new object?[] { null, 0, -1, 1.5, true, "1", 9007199254740992L })
                Assert.False(Accept(new { method, id, @params = args }));
        }
        Assert.False(Accept(new { id = 1, method = Read, @params = new { extra = 1 } }));
        Assert.False(ConsumeWith(new { idempotencyKey = Key, extra = 1 }));
        Assert.False(ConsumeWith(new { creditId = "card" }));
    }

    [Fact]
    public void RejectsInvalidIdempotencyKeysAndCardIds()
    {
        foreach (object? idempotencyKey in new object?[] { null, true, 1, "", Key + " ",
                     Key.Replace("-4c", "-1c"), Key.Replace("-8c", "-cc") })
            Assert.False(ConsumeWith(new { idempotencyKey }));
        foreach (object? creditId in new object?[] { null, 1, true, "", " ", "a\nb", new string('a', 513) })
            Assert.False(ConsumeWith(new { idempotencyKey = Key, creditId }));
    }

    [Fact]
    public void RejectsDuplicateFieldsAndUnpairedSurrogatesBeforeForwarding()
    {
        Assert.False(AcceptRaw("""{"id":1,"id":2,"method":"account/rateLimits/read","params":{}}"""));
        const string prefix = $$"""{"id":1,"method":"{{Consume}}","params":{"idempotencyKey":"{{Key}}",""";
        Assert.False(AcceptRaw(prefix + "\"creditId\":\"a\",\"creditId\":\"b\"}}"));
        Assert.False(AcceptRaw(prefix + "\"creditId\":\"\\ud800\"}}"));
    }
}
