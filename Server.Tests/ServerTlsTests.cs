using CoSync.Server;
using Xunit;

namespace CoSync.Server.Tests;

public class ServerTlsTests
{
    [Theory]
    [InlineData("http://127.0.0.1:27460", false)]
    [InlineData("http://localhost:27460", false)]
    [InlineData("http://[::1]:27460", false)]
    [InlineData("https://*:27460", false)]
    [InlineData("http://*:27460", true)]
    [InlineData("http://+:27460", true)]
    [InlineData("http://0.0.0.0:27460", true)]
    [InlineData("http://192.168.1.20:27460", true)]
    [InlineData("https://*:27460;http://0.0.0.0:80", true)]
    public void Plain_http_is_only_allowed_on_loopback(string urls, bool insecure)
    {
        Assert.Equal(insecure, ServerTls.InsecurePublicUrls(urls).Any());
    }

    [Fact]
    public void Certificate_is_created_once_and_reused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cosync-tls-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var first = ServerTls.LoadOrCreate(dir, out var created1);
            using var second = ServerTls.LoadOrCreate(dir, out var created2);
            Assert.True(created1);
            Assert.False(created2);
            Assert.True(first.HasPrivateKey);
            Assert.Equal(ServerTls.Fingerprint(first), ServerTls.Fingerprint(second));
            Assert.Matches("^[0-9a-f]{64}$", ServerTls.Fingerprint(first));
            Assert.Equal(95, ServerTls.Pretty(ServerTls.Fingerprint(first)).Length);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
