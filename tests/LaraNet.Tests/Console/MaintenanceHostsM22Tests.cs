using System.Net;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Maintenance;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>
/// M22: maintenance mode on both hosts (raw Kestrel and the ASP.NET Core adapter), with the allowed paths and the bypass
/// cookie going through the real pipeline, and the cache driver.
/// </summary>
public sealed class MaintenanceHostsM22Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-down-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private Application App(params (string Key, string Value)[] environment) => Application.Configure()
        .WithBasePath(_root)
        .WithEnvironmentStore(new InMemoryEnvironmentStore(environment.Select(static e => new KeyValuePair<string, string>(e.Key, e.Value))))
        .WithServices(static s => s.AddCache(static c => c.AddArray("array")))
        .WithMaintenanceMode(static o => o.Except.AddRange(["/health", "status/*"]))
        .WithRoutes(static routes => routes.Map(static r =>
        {
            r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home")));
            r.Get("/health", static (_, _) => ValueTask.FromResult(Response.Html("ok")));
            r.Get("/status/live", static (_, _) => ValueTask.FromResult(Response.Html("live")));
            r.Get("/__probe", static (_, _) => ValueTask.FromResult(Response.Html("probe")));
        }))
        .Build([]);

    [Theory]
    [InlineData(BrowserHostKind.RawKestrel)]
    [InlineData(BrowserHostKind.AspNetCore)]
    public async Task Down_blocks_requests_except_allowed_paths_and_the_bypass_on_both_hosts(BrowserHostKind kind)
    {
        await using var app = App();
        await using var host = await BrowserHost.StartAsync(app, kind);
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = host.BaseAddress };

        Assert.Equal(0, await app.Artisan.CallAsync("down", [new("--secret", "let-me-in"), new("--retry", 60), new("--refresh", 15)]));

        using (var blocked = await client.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
            Assert.Equal("60", blocked.Headers.GetValues("Retry-After").Single());
            Assert.Equal("15", blocked.Headers.GetValues("Refresh").Single());
        }
        Assert.Equal("ok", await client.GetStringAsync("/health"));
        Assert.Equal("live", await client.GetStringAsync("/status/live"));

        string cookie;
        using (var bypass = await client.GetAsync("/let-me-in"))
        {
            Assert.Equal(HttpStatusCode.Found, bypass.StatusCode);
            Assert.Equal("/", bypass.Headers.Location!.OriginalString);
            cookie = bypass.Headers.GetValues("Set-Cookie").Single(static c => c.StartsWith("laranet_maintenance=", StringComparison.Ordinal));
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/"))
        {
            request.Headers.Add("Cookie", cookie.Split(';')[0]);
            using var allowed = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal("home", await allowed.Content.ReadAsStringAsync());
        }

        Assert.Equal(0, await app.Artisan.CallAsync("up"));
        Assert.Equal("home", await client.GetStringAsync("/"));
    }

    [Fact]
    public async Task The_cache_driver_keeps_the_state_in_the_cache_store()
    {
        await using var app = App(("APP_MAINTENANCE_DRIVER", "cache"), ("APP_MAINTENANCE_STORE", "array"));
        Assert.IsType<CacheMaintenanceMode>(app.Services.GetRequiredService<IMaintenanceMode>());

        Assert.Equal(0, await app.Artisan.CallAsync("down", [new("--retry", 30)]));
        Assert.False(File.Exists(Path.Combine(_root, "storage", "framework", "down")));
        var stored = await app.Services.GetRequiredService<CacheManager>().Store("array").GetAsync<string>("illuminate:foundation:down");
        Assert.Matches("\"retry\": ?30", stored);

        await using var host = await BrowserHost.StartAsync(app);
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/")).StatusCode);

        Assert.Equal(0, await app.Artisan.CallAsync("down"));
        Assert.Contains("Maintenance mode options updated.", app.Artisan.Output(), StringComparison.Ordinal);
        Assert.Equal(0, await app.Artisan.CallAsync("up"));
        Assert.Null(await app.Services.GetRequiredService<CacheManager>().Store("array").GetAsync<string>("illuminate:foundation:down"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
    }
}
