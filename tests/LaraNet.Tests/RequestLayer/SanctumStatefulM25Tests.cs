using System.Net;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Web;
using LaraNet.Tests.Auth;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25: Sanctum's <c>EnsureFrontendRequestsAreStateful</c> options. The current-host placeholder reads the host through
/// TrustProxies (a forged forwarded host from an untrusted peer does not make a request stateful), and
/// <c>middleware.validate_csrf_token</c> can be turned off.
/// </summary>
public sealed class SanctumStatefulM25Tests
{
    [Fact]
    public async Task TheCurrentHostPlaceholderUsesTheHostTrustProxiesResolved()
    {
        var sanctum = new SanctumOptions();
        sanctum.Stateful.Clear();
        sanctum.Stateful.Add("__SANCTUM_CURRENT_REQUEST_HOST__");

        // The SPA on the application's own host is stateful; another origin is not.
        Assert.True(EnsureFrontendRequestsAreStateful.FromFrontend(
            M25Http.Create("GET", "https://app.test/api/user", [new("Referer", "https://app.test/settings")]), sanctum));
        Assert.False(EnsureFrontendRequestsAreStateful.FromFrontend(
            M25Http.Create("GET", "https://app.test/api/user", [new("Referer", "https://evil.test/")]), sanctum));

        // A forwarded host counts only from a trusted proxy.
        KeyValuePair<string, string>[] forged = [new("Referer", "https://evil.test/"), new("X-Forwarded-Host", "evil.test")];
        var untrusted = M25Http.Create("GET", "https://app.test/api/user", forged, peer: "203.0.113.9");
        var trusted = M25Http.Create("GET", "https://app.test/api/user", forged, peer: "10.0.0.1");
        var proxies = new TrustProxies(["10.0.0.1"]);
        bool? fromUntrusted = null, fromTrusted = null;
        await M25Http.Run(proxies, untrusted, r => { fromUntrusted = EnsureFrontendRequestsAreStateful.FromFrontend(r, sanctum); return Response.Text("ok"); });
        await M25Http.Run(proxies, trusted, r => { fromTrusted = EnsureFrontendRequestsAreStateful.FromFrontend(r, sanctum); return Response.Text("ok"); });
        Assert.False(fromUntrusted);
        Assert.True(fromTrusted);
    }

    [Fact]
    public async Task ValidateCsrfTokenCanBeTurnedOffForStatefulRequests()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o =>
        {
            o.TimeboxDuration = TimeSpan.Zero;
            o.Sanctum.ValidateCsrfToken = false;
        });
        await using var host = await BrowserHost.StartAsync(app);
        using var client = Browser.CreateClient(host.BaseAddress);
        var spa = new Browser(client);
        await spa.GetAsync("/login");
        await spa.PostFormAsync("/login", [new("email", "grace@example.com"), new("password", AuthTestApp.Password)]);

        // AuthTokensM17Tests shows the 419 with Sanctum's default; turned off, the session alone authenticates the write.
        using var write = await spa.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/spa-write"), m =>
        {
            m.Headers.TryAddWithoutValidation("Accept", "application/json");
            m.Headers.TryAddWithoutValidation("Referer", "https://spa.example.test/");
        });
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);
        Assert.Equal("wrote:Grace", spa.LastBody);
    }
}
