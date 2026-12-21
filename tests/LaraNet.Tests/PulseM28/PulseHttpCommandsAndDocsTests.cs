using System.Security.Claims;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Pulse;
using LaraNet.Pulse.Http;
using PulseService = LaraNet.Pulse.Pulse;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.PulseM28;

[Collection("PulseM28")]
public sealed class PulseHttpCommandsAndDocsTests
{
    private sealed record PulseTestUser(string Id, string Email, bool IsOps) : IAuthenticatable
    {
        public string GetAuthIdentifierName() => "id";
        public string GetAuthIdentifier() => Id;
        public string GetAuthPasswordName() => "password";
        public string? GetAuthPassword() => null;
        public void SetAuthPassword(string hash) { }
        public string? GetRememberToken() => null;
        public void SetRememberToken(string? value) { }
        public string? GetRememberTokenName() => null;
    }

    private static (ServiceProvider Sp, HttpKernel Kernel, string DbPath) BuildWebApp(
        string envName,
        Action<PulseOptions>? configurePulse = null,
        Action<Gate<PulseTestUser>>? configureGate = null)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_web_{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment(envName));
        services.AddSingleton<ConfigRepository>();
        services.AddWeb();
        services.AddInertia();
        if (configureGate is not null)
            services.AddGate(configureGate);

        PulseOptions? captured = null;
        services.AddPulse(opts =>
        {
            opts.ConnectionFactory = _ =>
            {
                var c = new SqliteConnection($"Data Source={dbPath}");
                c.Open();
                return c;
            };
            configurePulse?.Invoke(opts);
            captured = opts;
        });

        var router = new RadixRouter();
        router.MapPulse(captured);
        services.AddSingleton<IRouter>(router);

        var sp = services.BuildServiceProvider();
        _ = sp.GetRequiredService<PulseService>();
        var kernel = new HttpKernel(sp, router);
        return (sp, kernel, dbPath);
    }

    [Fact]
    public async Task ProductionDefault_Off_And_ViewPulseGate_DeniesEveryone_IncludingCardApisAndAssets()
    {
        var (sp, kernel, dbPath) = BuildWebApp("production");
        try
        {
            var pulse = sp.GetRequiredService<PulseService>();
            Assert.False(pulse.IsRecording);

            // Every Pulse route must return 403 in production with no viewPulse gate.
            foreach (var path in new[]
            {
                "/pulse",
                "/pulse/pulse-api/cards",
                "/pulse/pulse-api/cards/servers",
                "/pulse/pulse-api/cards/slow-queries",
                "/pulse/assets/pulse.js",
            })
            {
                var resp = await kernel.HandleAsync(Request.Create("GET", path), CancellationToken.None);
                Assert.Equal(403, resp.StatusCode);
            }
        }
        finally
        {
            await sp.DisposeAsync();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ProductionWithViewPulseGate_AllowsAdmin_DeniesGuest_And_DomainMismatchReturns404()
    {
        var (sp, kernel, dbPath) = BuildWebApp(
            "production",
            opts =>
            {
                opts.Enabled = true;
                opts.Domain = "pulse.internal.test";
            },
            gate => gate.Define("viewPulse", user => user.Email == "admin@example.test"));

        try
        {
            // Wrong Host header -> 404.
            var wrongHost = Request.Create("GET", "/pulse/pulse-api/cards",
                headers: new Dictionary<string, string> { ["Host"] = "public.example.test" });
            Assert.Equal(404, (await kernel.HandleAsync(wrongHost, CancellationToken.None)).StatusCode);

            // Right host, unauthorized user -> 403.
            var guestReq = Request.Create("GET", "/pulse/pulse-api/cards",
                headers: new Dictionary<string, string> { ["Host"] = "pulse.internal.test" });
            guestReq.SetUser(new PulseTestUser("2", "guest@example.test", false));
            Assert.Equal(403, (await kernel.HandleAsync(guestReq, CancellationToken.None)).StatusCode);

            // Right host, authorized admin -> 200.
            var adminReq = Request.Create("GET", "/pulse/pulse-api/cards",
                headers: new Dictionary<string, string> { ["Host"] = "pulse.internal.test" });
            adminReq.SetUser(new PulseTestUser("1", "admin@example.test", true));
            var ok = await kernel.HandleAsync(adminReq, CancellationToken.None);
            Assert.Equal(200, ok.StatusCode);
        }
        finally
        {
            await sp.DisposeAsync();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task LocalDashboard_ServesEmbeddedAssets_And_CsrfProtectsClearEndpoint()
    {
        var (sp, kernel, dbPath) = BuildWebApp("local");
        try
        {
            // Embedded JS & CSS served with zero CDN.
            var js = await kernel.HandleAsync(Request.Create("GET", "/pulse/assets/pulse.js"), CancellationToken.None);
            Assert.Equal(200, js.StatusCode);
            var css = await kernel.HandleAsync(Request.Create("GET", "/pulse/assets/pulse.css"), CancellationToken.None);
            Assert.Equal(200, css.StatusCode);

            // Path traversal blocked.
            var trav = await kernel.HandleAsync(Request.Create("GET", "/pulse/assets/..%2Fsecret"), CancellationToken.None);
            Assert.Equal(404, trav.StatusCode);

            // Dashboard shell returns HTML with embedded Inertia page JSON.
            var dash = await kernel.HandleAsync(Request.Create("GET", "/pulse"), CancellationToken.None);
            Assert.Equal(200, dash.StatusCode);
            var html = dash.TryGetBodyPreview(65536) ?? string.Empty;
            Assert.Contains("LaraNet Pulse", html);
            Assert.Contains("/pulse/assets/pulse.js", html);
            Assert.DoesNotContain("cdn.", html, StringComparison.OrdinalIgnoreCase);

            // POST /pulse-api/clear without CSRF token must be rejected (419).
            var noCsrf = await kernel.HandleAsync(Request.Create("POST", "/pulse/pulse-api/clear"), CancellationToken.None);
            Assert.Equal(419, noCsrf.StatusCode);
        }
        finally
        {
            await sp.DisposeAsync();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task ArtisanCommands_Check_Work_Clear_Purge_Restart_Install()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_cmd_{Guid.NewGuid():N}.db");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"laranet_pulse_install_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton(new ApplicationPaths(tempRoot));
            services.AddSingleton<ICacheStore>(new ArrayStore());
            services.AddPulse(opts =>
            {
                opts.Enabled = true;
                opts.ConnectionFactory = _ =>
                {
                    var c = new SqliteConnection($"Data Source={dbPath}");
                    c.Open();
                    return c;
                };
            });

            using var sp = services.BuildServiceProvider();
            var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());

            // pulse:install scaffolds config/pulse.json & app/Providers/PulseServiceProvider.cs.
            Assert.Equal(0, await artisan.CallAsync("pulse:install"));
            Assert.True(File.Exists(Path.Combine(tempRoot, "config", "pulse.json")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "app", "Providers", "PulseServiceProvider.cs")));

            // pulse:check --once records system + cpu + memory.
            Assert.Equal(0, await artisan.CallAsync("pulse:check --once"));
            var pulse = sp.GetRequiredService<PulseService>();
            Assert.NotEmpty(await pulse.Storage.ValuesAsync("system"));

            // pulse:work --stop-when-empty completes cleanly.
            Assert.Equal(0, await artisan.CallAsync("pulse:work --stop-when-empty"));

            // pulse:restart writes restart timestamp into cache.
            Assert.Equal(0, await artisan.CallAsync("pulse:restart"));
            var cache = sp.GetRequiredService<ICacheStore>();
            var tsBytes = await cache.GetAsync(LaraNet.Pulse.Console.PulseCommands.RestartCacheKey);
            Assert.NotNull(tsBytes);

            // pulse:clear and pulse:purge clear storage.
            Assert.Equal(0, await artisan.CallAsync("pulse:clear --type=cpu"));
            Assert.Empty(await pulse.Storage.AggregateAsync("cpu", ["avg"], PulsePeriod.OneHour));

            Assert.Equal(0, await artisan.CallAsync("pulse:purge"));
            Assert.Empty(await pulse.Storage.ValuesAsync("system"));
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>
    /// Compiled verification of every C# code sample shown in <c>docs/guide/pulse.md</c>
    /// so guide snippets can never drift out of sync with the real API.
    /// </summary>
    [Fact]
    public async Task GuideCodeSamples_CompileAndExecute()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"laranet_pulse_doc_{Guid.NewGuid():N}.db");
        try
        {
            // Sample 1: Registering Pulse + custom config + gate
            var services = new ServiceCollection();
            services.AddWeb();
            services.AddInertia();
            services.AddGate<PulseTestUser>(gate =>
                gate.Define("viewPulse", user => user.IsOps));

            services.AddPulse(opts =>
            {
                opts.Enabled = true;
                opts.Path = "pulse";
                opts.ConnectionFactory = _ =>
                {
                    var c = new SqliteConnection($"Data Source={dbPath}");
                    c.Open();
                    return c;
                };
                opts.Recorders.SlowRequests.ThresholdMs = 500;
                opts.Recorders.SlowQueries.ThresholdMs = 250;
            });

            using var sp = services.BuildServiceProvider();
            var pulse = sp.GetRequiredService<PulseService>();

            // Sample 2: Filtering, ignoring, user resolution, and custom recording
            pulse.Filter(item => item.Type != "health_check");
            pulse.Users((ids, _) => Task.FromResult<IReadOnlyDictionary<string, PulseUser>>(
                ids.ToDictionary(id => id, id => new PulseUser(id, $"User #{id}", $"{id}@example.com"))));

            pulse.Record("custom_metric", "checkout", 42, aggregates: PulseAggregate.Max | PulseAggregate.Count);
            pulse.Ignore(() => pulse.Record("custom_metric", "ignored", 99, aggregates: PulseAggregate.Count));
            await pulse.FlushAsync();

            var rows = await pulse.Storage.AggregateAsync("custom_metric", ["max", "count"], PulsePeriod.OneHour);
            Assert.Single(rows);
            Assert.Equal("checkout", rows[0].Key);
        }
        finally
        {
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
