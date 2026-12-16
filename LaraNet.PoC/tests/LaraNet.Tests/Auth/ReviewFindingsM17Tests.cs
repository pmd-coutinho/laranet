using System.Diagnostics;
using System.Net;
using System.Text.Json;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// One test (or more) per finding of the M17 review (docs/evidence/m17-review/findings.md), each failing without its
/// fix. Each host takes a free port.
/// </summary>
public sealed class ReviewFindingsM17Tests
{
    private static Action<HttpRequestMessage> From(string clientIp, Action<HttpRequestMessage>? more = null) => m =>
    {
        m.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp);
        more?.Invoke(m);
    };

    private static void TrustLoopbackProxy(IServiceCollection services)
    {
        var options = new WebOptions();
        options.TrustedProxies.Add(IPNetwork.Parse("127.0.0.0/8"));
        options.TrustedProxies.Add(IPNetwork.Parse("::1/128"));
        services.Replace(ServiceDescriptor.Singleton(options));
    }

    private static async Task<HttpResponseMessage> LoginFromAsync(Browser browser, string clientIp, string password)
    {
        await browser.GetAsync("/login", From(clientIp));
        return await browser.PostFormAsync("/login", [new("email", "ada@example.com"), new("password", password)], configure: From(clientIp));
    }

    // M1: behind a trusted proxy the login lockout is keyed on the client's address, not the proxy's, so an attacker
    // who fails five times locks out only their own address for that email.
    [Fact]
    public async Task M1_LoginLockout_BehindATrustedProxy_IsPerClientIp_NotPerProxy()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero, services: TrustLoopbackProxy);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);

        var attacker = new Browser(client);
        for (var i = 0; i < 5; i++)
        {
            using var failed = await LoginFromAsync(attacker, "203.0.113.7", "wrong");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        }
        using (var locked = await LoginFromAsync(attacker, "203.0.113.7", AuthTestApp.Password))
            Assert.StartsWith("throttled:", attacker.LastBody);

        // The victim, from another address through the same proxy, still signs in.
        var victim = new Browser(client);
        using (var signedIn = await LoginFromAsync(victim, "198.51.100.20", AuthTestApp.Password))
            Assert.Equal(HttpStatusCode.Found, signedIn.StatusCode);
    }

    [Fact]
    public void M1_ClientIp_BelievesXForwardedFor_OnlyFromATrustedPeer()
    {
        var trusted = new ServiceCollection();
        TrustLoopbackProxy(trusted);
        using var trustedServices = trusted.BuildServiceProvider();
        using var untrustedServices = new ServiceCollection().AddSingleton(new WebOptions()).BuildServiceProvider();

        Request Make(IServiceProvider services, string peer, string? forwarded)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            if (forwarded is not null)
                context.Request.Headers["X-Forwarded-For"] = forwarded;
            return new Request(context.Request) { Services = services };
        }

        // The client is the rightmost address that is not a trusted proxy; entries a client wrote to the left are ignored.
        Assert.Equal("198.51.100.20", Make(trustedServices, "127.0.0.1", "1.2.3.4, 198.51.100.20").ClientIp());
        Assert.Equal("198.51.100.20", Make(trustedServices, "127.0.0.1", "198.51.100.20, 127.0.0.5").ClientIp());
        Assert.Equal("198.51.100.20", Make(trustedServices, "::ffff:127.0.0.1", "198.51.100.20:4711").ClientIp());
        Assert.Equal("2001:db8::1", Make(trustedServices, "::1", "[2001:db8::1]:443").ClientIp());
        Assert.Equal("127.0.0.1", Make(trustedServices, "127.0.0.1", "not-an-ip").ClientIp());
        Assert.Equal("127.0.0.1", Make(trustedServices, "127.0.0.1", null).ClientIp());
        // Spoofed from an untrusted peer, or with no trusted proxies configured: the peer's address.
        Assert.Equal("192.0.2.9", Make(trustedServices, "192.0.2.9", "1.2.3.4").ClientIp());
        Assert.Equal("127.0.0.1", Make(untrustedServices, "127.0.0.1", "1.2.3.4").ClientIp());
    }

    // M1 (ThrottleRequests) and m2: guests are throttled per client address behind the proxy, and a user signed in
    // through the token guard is throttled per user, whatever address the requests come from.
    [Fact]
    public async Task M1_m2_ThrottleRequests_KeysGuestsByClientIp_AndTokenUsersByUser()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(services: TrustLoopbackProxy, routes: router =>
        {
            router.Get("/m17/guest-limited", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Throttle.With(2, 1));
            router.Get("/m17/user-limited", static (_, _) => ValueTask.FromResult(Response.Text("ok")), Requires.Auth("api"), Throttle.With(2, 1));
        });
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);
        static void Json(HttpRequestMessage m) => m.Headers.TryAddWithoutValidation("Accept", "application/json");
        static void Token(HttpRequestMessage m)
        {
            Json(m);
            m.Headers.TryAddWithoutValidation("Authorization", "Bearer ada-api-token");
        }

        async Task<HttpStatusCode> StatusAsync(string path, string ip, Action<HttpRequestMessage> configure)
        {
            using var response = await browser.GetAsync(path, From(ip, configure));
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await StatusAsync("/m17/guest-limited", "203.0.113.1", Json));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync("/m17/guest-limited", "203.0.113.1", Json));
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusAsync("/m17/guest-limited", "203.0.113.1", Json));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync("/m17/guest-limited", "203.0.113.2", Json));

        Assert.Equal(HttpStatusCode.OK, await StatusAsync("/m17/user-limited", "203.0.113.10", Token));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync("/m17/user-limited", "203.0.113.11", Token));
        Assert.Equal(HttpStatusCode.TooManyRequests, await StatusAsync("/m17/user-limited", "203.0.113.12", Token));
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(logLevel + ": " + formatter(state, exception));
    }

    // m1: a stored hash's own costs no longer decide how much work a login does. Above the limits, Check refuses at
    // once (the bcrypt cost 31 hash would take about a day) and logs why.
    [Fact]
    public void m1_Check_RefusesStoredHashesAboveTheCostLimits_WithoutHashing_AndLogs()
    {
        var logger = new ListLogger<HashManager>();
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 }, logger);
        var cheap = Bcrypt.HashPassword("pw", 4);
        Assert.True(hasher.Check("pw", cheap));

        var watch = Stopwatch.StartNew();
        Assert.False(hasher.Check("pw", cheap.Replace("$2y$04$", "$2y$31$", StringComparison.Ordinal)));
        Assert.False(hasher.Check("pw", cheap.Replace("$2y$04$", "$2y$17$", StringComparison.Ordinal)));
        Assert.False(PasswordHashing.Verify("pw", cheap.Replace("$2y$04$", "$2a$31$", StringComparison.Ordinal)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.Equal(2, logger.Messages.Count);
        Assert.All(logger.Messages, m => Assert.StartsWith("Warning: Refused to check a stored password hash: bcrypt cost", m));

        var argon = new HashManager(new HashingOptions { Driver = "argon2id", ArgonMemory = 1024, ArgonTime = 1, ArgonThreads = 1 }, logger);
        var small = argon.Make("pw");
        Assert.True(argon.Check("pw", small));
        logger.Messages.Clear();
        watch.Restart();
        foreach (var over in new[] { "m=1048576,t=1,p=1", "m=1024,t=999999999,p=1", "m=1024,t=1,p=17", "m=262145,t=1,p=1" })
            Assert.False(argon.Check("pw", small.Replace("m=1024,t=1,p=1", over, StringComparison.Ordinal)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.Equal(4, logger.Messages.Count);
        Assert.All(logger.Messages, m => Assert.Contains("is above the limits m=262144, t=16, p=16", m, StringComparison.Ordinal));

        // The configured costs always pass, whatever the limits say.
        var limits = new HashLimits { MaxBcryptCost = 10, MaxArgonMemory = 100 }.AtLeast(new HashingOptions { BcryptRounds = 12, ArgonMemory = 65536 });
        Assert.Equal((12, 65536, 16, 16), (limits.MaxBcryptCost, limits.MaxArgonMemory, limits.MaxArgonTime, limits.MaxArgonThreads));
        // Raised limits let a bigger hash through (cost 5 under a limit lowered to 4 is refused, then accepted).
        var five = Bcrypt.HashPassword("pw", 5);
        Assert.False(new HashManager(new HashingOptions { BcryptRounds = 4, Limits = new HashLimits { MaxBcryptCost = 4 } }).Check("pw", five));
        Assert.True(new HashManager(new HashingOptions { BcryptRounds = 4, Limits = new HashLimits { MaxBcryptCost = 5 } }).Check("pw", five));
    }

    // m3, n2: Laravel's own signed URLs for the review's edge cases, recorded from PHP (conformance/m17-laravel).
    private static JsonElement Laravel => HashingM17Tests.Laravel.RootElement;

    private static Application BuildSignedApp() => Application.Configure()
        .WithServices(s =>
        {
            s.AddWeb();
            s.AddAppKey(AuthTestApp.AppKeyValue);
            s.AddSignedUrls("http://localhost:8000");
        })
        .WithRoutes(r => r.Map(router =>
        {
            static ValueTask<Response> None(IServiceProvider _, Request __) => ValueTask.FromResult(Response.Text(""));
            router.Get("/unsubscribe/{user}", None).Name("unsubscribe");
            router.Get("/download", None).Name("download");
            router.Get("/posts/{post}/comments/{comment}", None).Name("comments.show");
        }))
        .Build();

    // A request for the URL exactly as a client sends it, for routes LaraNet would not match ("/unsubscribe/a/b").
    private static Request RequestFor(IServiceProvider services, string url, string host = "localhost:8000")
    {
        var root = "http://" + host;
        var target = url.StartsWith(root, StringComparison.Ordinal) ? url[root.Length..] : url;
        var context = new DefaultHttpContext();
        var question = target.IndexOf('?');
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(host);
        context.Request.Path = PathString.FromUriComponent(question >= 0 ? target[..question] : target);
        context.Request.QueryString = new QueryString(question >= 0 ? target[question..] : string.Empty);
        context.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
        context.Request.Headers.Host = host;
        return new Request(context.Request) { Services = services };
    }

    [Fact]
    public async Task m3_SignedUrls_WithSlashesAndDontEncodeCharacters_AndIntegerKeys_AreLaravelsBytes()
    {
        await using var app = BuildSignedApp();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var cases = Laravel.GetProperty("signedEdge").EnumerateArray().ToList();
        Assert.Equal(12, cases.Count);
        foreach (var entry in cases)
        {
            var url = entry.GetProperty("url").GetString()!;
            var absolute = entry.GetProperty("absolute").GetBoolean();
            var expires = entry.GetProperty("expires").ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeSeconds(entry.GetProperty("expires").GetInt64()) : (DateTimeOffset?)null;
            var pairs = entry.GetProperty("pairs").EnumerateArray()
                .Select(p => (p[0].GetString()!, p[1].ValueKind == JsonValueKind.Null ? null : p[1].GetString())).ToArray();
            Assert.Equal(url, signer.SignedRoute(null, entry.GetProperty("route").GetString()!, pairs, expires, absolute));
            Assert.True(entry.GetProperty("valid").GetBoolean());
            Assert.True(signer.HasValidSignature(RequestFor(app.Services, url), absolute), url);
        }

        // An IPv6 literal root stays as given (Laravel would rawurlencode its brackets and then reject its own URL).
        var ipv6 = new UrlSigner(app.Services.GetRequiredService<UrlGenerator>(), app.Services.GetRequiredService<AppKey>()) { Root = "http://[::1]:8000" };
        var ipv6Url = ipv6.SignedRoute(null, "unsubscribe", ("user", "a/b"));
        Assert.StartsWith("http://[::1]:8000/unsubscribe/a/b?signature=", ipv6Url, StringComparison.Ordinal);
        Assert.True(ipv6.HasValidSignature(RequestFor(app.Services, ipv6Url, "[::1]:8000")));

        // Keys PHP 8's ksort cannot order consistently (9 < 10 as integers, "10" < "5x" < "9" as strings): Laravel's
        // URL then depends on its sort algorithm, not on the comparison. LaraNet refuses them instead of guessing.
        foreach (var ambiguous in Laravel.GetProperty("signedAmbiguousOrder").EnumerateArray())
        {
            var pairs = ambiguous.GetProperty("pairs").EnumerateArray().Select(p => (p[0].GetString()!, (string?)p[1].GetString())).ToArray();
            var error = Assert.Throws<ArgumentException>(() => signer.SignedRoute(null, "download", pairs));
            Assert.Contains("ksort has no consistent order", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task n2_AnEmptyQuerySegment_IsPartOfTheSignedString_AsInLaravel()
    {
        await using var app = BuildSignedApp();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var empty = Laravel.GetProperty("emptySegment");
        // Inserting "&&" after signing changes the signed string: Laravel rejects it, and so does LaraNet now.
        Assert.False(empty.GetProperty("valid").GetBoolean());
        Assert.False(signer.HasValidSignature(RequestFor(app.Services, empty.GetProperty("url").GetString()!)));
        // A URL signed over "a=1&&b=2" verifies in both.
        Assert.True(empty.GetProperty("signedOverEmptyValid").GetBoolean());
        Assert.True(signer.HasValidSignature(RequestFor(app.Services, empty.GetProperty("signedOverEmpty").GetString()!)));
    }

    private sealed class ListLoggerFactory : ILoggerFactory
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Category(this, categoryName);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Category(ListLoggerFactory owner, string name) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Messages)
                    owner.Messages.Add($"{logLevel} {name}: {formatter(state, exception)}");
            }
        }
    }

    private sealed class CountingHasher(IHasher inner) : IHasher
    {
        public int Checks;

        public PasswordInfo Info(string hashedValue) => inner.Info(hashedValue);

        public string Make(string value, HashOptions? options = null) => inner.Make(value, options);

        public bool Check(string value, string? hashedValue)
        {
            Interlocked.Increment(ref Checks);
            return inner.Check(value, hashedValue);
        }

        public bool NeedsRehash(string hashedValue, HashOptions? options = null) => inner.NeedsRehash(hashedValue, options);
    }

    private static async Task<HttpResponseMessage> LoginWithAsync(Browser browser, string email, string password, bool remember)
    {
        await browser.GetAsync("/login");
        var fields = new List<KeyValuePair<string, string>> { new("email", email), new("password", password) };
        if (remember)
            fields.Add(new("remember", "1"));
        return await browser.PostFormAsync("/login", fields);
    }

    // m4: an unknown email runs the same password check as a wrong password, so a host whose hash outlasts the
    // timebox does not tell the two apart (Laravel relies on the timebox alone).
    [Fact]
    public async Task m4_AnUnknownEmail_CostsOnePasswordCheck_LikeAWrongPassword()
    {
        var fixture = new AuthTestApp();
        var counting = new CountingHasher(new HashManager(new HashingOptions { BcryptRounds = 4 }));
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero,
            services: s => s.Replace(ServiceDescriptor.Singleton<IHasher>(counting)));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);

        using (var unknown = await LoginWithAsync(new Browser(client), "nobody@example.com", "whatever", false))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal(1, counting.Checks);
        // The dummy hash is made once per hasher, with its algorithm and cost.
        using (var again = await LoginWithAsync(new Browser(client), "nobody@example.org", "whatever", false))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
        Assert.Equal(2, counting.Checks);
    }

    // m5: no APP_KEY fails the build outside local/development/testing, as Laravel's MissingAppKeyException; inside
    // them it warns.
    [Fact]
    public void m5_AnEphemeralAppKey_FailsStartupInProduction_AndWarnsInDevelopment()
    {
        using var configured = new ServiceCollection().AddAppKey(AuthTestApp.AppKeyValue).BuildServiceProvider();
        AppKeyStartup.Validate(configured, "production"); // a configured key: nothing to say

        var logs = new ListLoggerFactory();
        using var ephemeral = new ServiceCollection().AddSingleton<ILoggerFactory>(logs)
            .AddSingleton(new AppKey(AppKey.Generate(), isEphemeral: true)).BuildServiceProvider();
        foreach (var environment in new[] { "production", "Production", "staging" })
        {
            var error = Assert.Throws<InvalidOperationException>(() => AppKeyStartup.Validate(ephemeral, environment));
            Assert.StartsWith("No application encryption key has been specified.", error.Message, StringComparison.Ordinal);
        }
        Assert.Empty(logs.Messages);
        foreach (var environment in new[] { "local", "Development", "testing" })
            AppKeyStartup.Validate(ephemeral, environment);
        Assert.Equal(3, logs.Messages.Count);
        Assert.All(logs.Messages, m => Assert.StartsWith("Warning LaraNet.AppKey: WARNING: APP_KEY is not set.", m, StringComparison.Ordinal));

        // Verification 1, v2: the APP_ENV environment variable comes before the app's configuration.
        if (Environment.GetEnvironmentVariable("APP_ENV") is { Length: > 0 } fromEnvironment)
            Assert.Equal(fromEnvironment, AppKeyStartup.EnvironmentName(new AppConfig().Set("APP_ENV", "staging")));

        // Application.Build runs the check: this test process is APP_ENV=testing (TestEnvironmentM17), so it warns.
        var buildLogs = new ListLoggerFactory();
        using var app = Application.Configure()
            .WithServices(s => s.AddSingleton<ILoggerFactory>(buildLogs).AddSignedUrls())
            .Build();
        Assert.Contains(buildLogs.Messages, m => m.Contains("APP_KEY is not set", StringComparison.Ordinal) && m.Contains("(testing environment)", StringComparison.Ordinal));
    }

    // n6: the guard's login and logout clear M9's "_auth_id", the session guard's key wins in UserId(), and M9's
    // request.Login refuses to run beside a session guard (the guard would not read what it writes).
    [Fact]
    public async Task n6_TheGuard_ClearsM9sCookieLoginKey_AndRequestLoginRefusesBesideAGuard()
    {
        var fixture = new AuthTestApp();
        await using var app = fixture.Build(auth: o => o.TimeboxDuration = TimeSpan.Zero, routes: router => router.Web().Group(web =>
        {
            web.Get("/m17/plant-m9-login", static (_, request) =>
            {
                request.Session().Put("_auth_id", "2"); // a key M9's request.Login left behind
                return ValueTask.FromResult(Response.Text("planted"));
            });
            web.Get("/m17/user-id", static (_, request) => ValueTask.FromResult(Response.Text("id:" + (request.UserId() ?? "none") + ":" + (request.Session().Get("_auth_id") ?? "-"))));
            web.Get("/m17/m9-login", static (_, request) =>
            {
                try
                {
                    request.Login(new M17User { Id = 2 }, "2");
                    return ValueTask.FromResult(Response.Text("signed-in"));
                }
                catch (InvalidOperationException error)
                {
                    return ValueTask.FromResult(Response.Text("refused:" + error.Message));
                }
            });
        }));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/m17/plant-m9-login");
        await browser.GetAsync("/m17/user-id");
        Assert.Equal("id:2:2", browser.LastBody);
        using (var login = await LoginWithAsync(browser, "ada@example.com", AuthTestApp.Password, false))
            Assert.Equal(HttpStatusCode.Found, login.StatusCode);
        await browser.GetAsync("/m17/user-id");
        Assert.Equal("id:1:-", browser.LastBody);

        await browser.GetAsync("/m17/m9-login");
        Assert.StartsWith("refused:With AddAuth and a session guard", browser.LastBody);
    }

    private sealed class NoRememberTokens(IUserProvider inner) : IUserProvider
    {
        public ValueTask<object?> RetrieveByIdAsync(string identifier, CancellationToken ct = default) => inner.RetrieveByIdAsync(identifier, ct);

        public ValueTask<object?> RetrieveByTokenAsync(string identifier, string token, CancellationToken ct = default) => ValueTask.FromResult<object?>(null);

        public ValueTask UpdateRememberTokenAsync(object user, string token, CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask<object?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default) => inner.RetrieveByCredentialsAsync(credentials, ct);

        public ValueTask<bool> ValidateCredentialsAsync(object user, IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default) => inner.ValidateCredentialsAsync(user, credentials, ct);

        public ValueTask RehashPasswordIfRequiredAsync(object user, IReadOnlyDictionary<string, string?> credentials, bool force = false, CancellationToken ct = default) => inner.RehashPasswordIfRequiredAsync(user, credentials, force, ct);

        public string GetAuthIdentifier(object user) => inner.GetAuthIdentifier(user);

        public string? GetAuthPassword(object user) => inner.GetAuthPassword(user);

        public string? GetRememberToken(object user) => null;

        public void SetRememberToken(object user, string? token) { }
    }

    // n7: remember me for a user type without a remember token queues no "id||hash" cookie (it could never sign in)
    // and logs why; the login itself succeeds.
    [Fact]
    public async Task n7_RememberMe_WithoutARememberToken_QueuesNoCookie_AndLogs()
    {
        var fixture = new AuthTestApp();
        var logs = new ListLoggerFactory();
        await using var app = fixture.Build(
            auth: o => { o.TimeboxDuration = TimeSpan.Zero; o.Provider("users", _ => new NoRememberTokens(fixture.Users)); },
            services: s => s.AddSingleton<ILoggerFactory>(logs));
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using var login = await LoginWithAsync(browser, "ada@example.com", AuthTestApp.Password, remember: true);
        Assert.Equal(HttpStatusCode.Found, login.StatusCode);
        Assert.DoesNotContain(login.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [], c => c.StartsWith("remember_web_", StringComparison.Ordinal));
        Assert.Contains(logs.Messages, m => m.StartsWith("Warning LaraNet.Auth.SessionGuard: Remember me was asked for, but the [web] guard's provider returned no remember token for M17User", StringComparison.Ordinal));
    }
}
