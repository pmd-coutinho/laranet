using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 review: Laravel's <c>$middleware-&gt;statefulApi()</c> and <c>throttleApi()</c> change the <c>api</c> group, so
/// every route in it gets Sanctum's stateful pipeline and <c>throttle:api</c>; routes outside it get neither.
/// </summary>
public sealed class ApiGroupM25Tests
{
    private static Application App(bool stateful, bool throttle) => Application.Configure()
        .WithServices(static s =>
        {
            s.AddWeb();
            s.AddSessionStore(static _ => new InMemorySessionStore());
            s.AddSanctum(static o => o.Stateful.Add("spa.test"));
            s.AddCache();
        })
        .WithMiddleware(m =>
        {
            if (stateful)
                m.StatefulApi();
            if (throttle)
                m.ThrottleApi();
        })
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Api().Group(static api => api.Post("/api/write", static (_, request) => ValueTask.FromResult(Response.Text("wrote"))));
            router.Post("/hooks/write", static (_, _) => ValueTask.FromResult(Response.Text("hook")));
        }))
        .Build();

    private static async Task<int> Post(Application app, string path, string? referer = null)
    {
        var headers = new Dictionary<string, string> { ["Accept"] = "application/json" };
        if (referer is not null)
            headers["Referer"] = referer;
        return (await app.Kernel.HandleAsync(Request.Create("POST", path, headers: headers), CancellationToken.None)).StatusCode;
    }

    [Fact]
    public async Task StatefulApiGivesTheSpaSessionsAndCsrfOnApiRoutesOnly()
    {
        await using var app = App(stateful: true, throttle: false);
        // A request from the SPA's origin runs the session and CSRF pipeline: no token, 419.
        Assert.Equal(419, await Post(app, "/api/write", "https://spa.test/settings"));
        // Another origin, or none, stays stateless: a token client is not asked for CSRF.
        Assert.Equal(200, await Post(app, "/api/write", "https://evil.test/"));
        Assert.Equal(200, await Post(app, "/api/write"));
        // A route outside the api group is untouched.
        Assert.Equal(200, await Post(app, "/hooks/write", "https://spa.test/settings"));

        await using var without = App(stateful: false, throttle: false);
        Assert.Equal(200, await Post(without, "/api/write", "https://spa.test/settings"));
    }

    [Fact]
    public async Task ThrottleApiLimitsApiRoutesWithTheApiLimiter()
    {
        await using var app = App(stateful: false, throttle: true);
        app.Services.GetRequiredService<RateLimiter>().For("api", static _ => RateLimit.PerMinute(2).By("everyone"));

        Assert.Equal(200, await Post(app, "/api/write"));
        Assert.Equal(200, await Post(app, "/api/write"));
        var limited = await app.Kernel.HandleAsync(Request.Create("POST", "/api/write"), CancellationToken.None);
        Assert.Equal(429, limited.StatusCode);
        Assert.Equal("2", limited.GetHeader("X-RateLimit-Limit"));
        for (var i = 0; i < 3; i++)
            Assert.Equal(200, await Post(app, "/hooks/write"));

        // Without throttleApi() the group has no limiter.
        await using var without = App(stateful: false, throttle: false);
        for (var i = 0; i < 3; i++)
            Assert.Equal(200, await Post(without, "/api/write"));
    }
}
