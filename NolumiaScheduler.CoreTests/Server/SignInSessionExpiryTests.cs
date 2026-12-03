using System.Net;
using System.Text;
using System.Text.Json;
using NolumiaScheduler.Infrastructure.Auth;
using NolumiaScheduler.Infrastructure.Server;

namespace NolumiaScheduler.CoreTests.Server;

/// <summary>
/// The app tells the user loudly when the server sign-in runs out, so the session must say when the
/// sign-in service refused the stored refresh token, apart from the user signing out and from being offline.
/// </summary>
[TestClass]
public class SignInSessionExpiryTests
{
    private static readonly Uri Issuer = new("https://identity.example.test/tenant");

    private string _dir = null!;
    private string _file = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"nolumia-expiry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, "auth.bin");
        File.WriteAllText(_file, JsonSerializer.Serialize(new { RefreshToken = "stored", UserName = "kyon" }));
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_dir, recursive: true);

    [TestMethod]
    public async Task RefusedRefreshToken_SignsOutAndRaisesExpired()
    {
        using var session = CreateSession(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
        var expired = 0;
        var changed = 0;
        session.Expired += (_, _) => expired++;
        session.Changed += (_, _) => changed++;

        var token = await session.GetAccessTokenAsync(CancellationToken.None);

        Assert.IsNull(token);
        Assert.IsFalse(session.IsSignedIn);
        Assert.AreEqual(1, expired);
        Assert.AreEqual(1, changed);
    }

    [TestMethod]
    public async Task UnreachableSignInService_KeepsSignInAndDoesNotRaiseExpired()
    {
        using var session = CreateSession(HttpStatusCode.ServiceUnavailable, """{"error":"temporarily_unavailable"}""");
        var expired = 0;
        session.Expired += (_, _) => expired++;

        await Assert.ThrowsExactlyAsync<ServerException>(() => session.GetAccessTokenAsync(CancellationToken.None));

        Assert.IsTrue(session.IsSignedIn);
        Assert.AreEqual(0, expired);
    }

    [TestMethod]
    public void SignOutByUser_DoesNotRaiseExpired()
    {
        using var session = CreateSession(HttpStatusCode.OK, "{}");
        var expired = 0;
        session.Expired += (_, _) => expired++;

        session.SignOut();

        Assert.IsFalse(session.IsSignedIn);
        Assert.AreEqual(0, expired);
    }

    private SignInSession CreateSession(HttpStatusCode tokenStatus, string tokenBody)
    {
        var settings = new OidcSettings(Issuer, "client", new Uri("http://127.0.0.1:48663/callback"), OidcSettings.DefaultScope);
        var http = new HttpClient(new FakeIdentityProvider(tokenStatus, tokenBody));
        return new SignInSession(new OidcClient(http, settings), new PlainProtector(), _file);
    }

    private sealed class FakeIdentityProvider(HttpStatusCode tokenStatus, string tokenBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var response = path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, """{"authorization_endpoint":"https://identity.example.test/tenant/authorize","token_endpoint":"https://identity.example.test/tenant/token"}""")
                : Json(tokenStatus, tokenBody);
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[] Protect(byte[] plain) => plain;

        public byte[] Unprotect(byte[] protectedData) => protectedData;
    }
}
