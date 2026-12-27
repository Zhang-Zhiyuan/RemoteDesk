using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class FleetUpdateTests
{
    [Fact]
    public void UpdateDirectoryUsesOnlyKnownCodesAndBoundedVersionsAndProgress()
    {
        var progress = FleetStatus.Read(JsonSerializer.SerializeToElement(new
            { updateStatus = new { stage = "download", target = "1.0.102", percent = 45 } }));
        Assert.Equal("下载中 45%", progress.Display);
        Assert.Equal("1.0.102", progress.Target);
        Assert.Equal("已暂缓 · 正在控制其他设备", new FleetStatus("viewing", "1.0.102").Display);
        var invalid = FleetStatus.Read(JsonSerializer.SerializeToElement(new
            { updateStatus = new { stage = "download", target = "x", percent = 101 } }));
        Assert.Null(invalid.Percent);
        Assert.Equal("", invalid.Target);
        var fallback = FleetStatus.Read(JsonSerializer.SerializeToElement(new { }));
        Assert.Equal(fallback.Display, new FleetStatus("untrusted relay output", "").Display);
        Assert.Equal("download", JsonSerializer.SerializeToElement(progress).GetProperty("stage").GetString());
    }

    [Fact]
    public void OnlyAnExplicitDownloadLimitTriggersTheShortRetry()
    {
        const string busy = "更新下载繁忙，请稍后重试。";
        void Check(object reply) => FleetUpdate.EnsureDownloadReady(JsonSerializer.SerializeToElement(reply));
        var limited = Assert.Throws<FleetDownloadBusyException>(() => Check(new { ok = false, code = "update-busy" }));
        Assert.Throws<FleetDownloadBusyException>(() => Check(new { ok = false, code = "relay-upgrading" }));
        Assert.InRange(limited.RetrySeconds, 15, 30);
        Assert.Throws<FleetDownloadBusyException>(() => Check(new { ok = false, error = busy }));
        Assert.Throws<RelayProtocolException>(() => Check(new { ok = false, error = busy, code = "different" }));
        Assert.Throws<RelayProtocolException>(() => Check(new { ok = false, error = busy + "稍后" }));
        Assert.Throws<RelayProtocolException>(() => Check(new { error = busy }));
        Assert.Throws<RelayAccessDeniedException>(() => Check(new { ok = false, error = "中继访问密钥错误。" }));
        Check(new { ok = true, code = "update-busy" });
        Assert.Equal("中继下载繁忙 · 等待自动重试", new FleetStatus("capacity", "1.0.102").Display);
    }

    [Fact]
    public void OnlyTheSignedWindowsPackageCanBeScheduled()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Fleet test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var publisher = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        string hash = new('a', 64);
        var signed = Encoding.ASCII.GetBytes($"RemoteDesk/fleet/v1\n1.0.56\n20261120000000\nwin-x64\n42\n{hash}");
        var signature = Convert.ToBase64String(key.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        JsonElement Ticket(string platform, int size) => JsonSerializer.SerializeToElement(new
            { version = "1.0.56", build = "20261120000000", platform, size, sha256 = hash, signature });
        var ticket = Ticket("win-x64", 42);
        Assert.Equal(hash, FleetUpdate.Verify(ticket, publisher).Sha256);
        Assert.Throws<CryptographicException>(() => FleetUpdate.Verify(Ticket("win-x64", 43), publisher));
        Assert.Throws<InvalidDataException>(() => FleetUpdate.Verify(Ticket("android", 42), publisher));
        using var productionPublisher = FleetUpdate.LoadPublisher();
        Assert.Throws<CryptographicException>(() => FleetUpdate.Verify(ticket, productionPublisher));
    }
}
