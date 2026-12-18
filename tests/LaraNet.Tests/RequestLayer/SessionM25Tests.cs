using System.Text.Json.Nodes;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Tests.Cache;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>M25: the file and Redis session stores, typed values, <c>config/session.php</c>, and regeneration with every store.</summary>
public sealed class SessionM25Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "laranet-m25-sessions-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static SessionState State(string? id = null, string value = "v")
        => new(id ?? Session.NewId(), new Dictionary<string, string> { ["k"] = value }, [], [], 0, 0);

    // ---------------------------------------------------------------------------------------------------------------
    // The file store
    // ---------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("../../../../etc/passwd")]
    [InlineData("..")]
    [InlineData("/etc/passwd")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/..")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.")]
    [InlineData("")]
    public async Task AFileStoreNeverTurnsATamperedIdIntoAPath(string id)
    {
        var store = new FileSessionStore(_directory, TimeSpan.FromHours(2));
        Assert.Null(store.PathOf(id));
        Assert.Null(await store.LoadAsync(id, default));
        await store.DestroyAsync(id, default);
        await Assert.ThrowsAnyAsync<Exception>(async () => await store.SaveAsync(State(id), DateTimeOffset.UtcNow.AddHours(1), exists: false, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public void AFileStoreCreatesItsDirectoryForTheOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
            return;
        var nested = Path.Combine(_directory, "sessions");
        _ = new FileSessionStore(nested, TimeSpan.FromHours(2));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(nested));
    }

    [Fact]
    public async Task AFileStoreWritesAtomicallyForTheOwnerOnly()
    {
        var store = new FileSessionStore(_directory, TimeSpan.FromHours(2));
        var state = State();
        Assert.Equal(state.Id, await store.SaveAsync(state, DateTimeOffset.UtcNow.AddHours(1), exists: false, default));
        Assert.Equal([state.Id], Directory.EnumerateFiles(_directory).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_directory, state.Id)));
        Assert.Equal("v", (await store.LoadAsync(state.Id, default))!.Data["k"]);

        await store.SaveAsync(State(state.Id, "w"), DateTimeOffset.UtcNow.AddHours(1), exists: true, default);
        Assert.Equal("w", (await store.LoadAsync(state.Id, default))!.Data["k"]);
        Assert.Single(Directory.EnumerateFiles(_directory)); // no temporary file left

        // A new session never overwrites an existing one; an update never resurrects a destroyed one.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.SaveAsync(State(state.Id), DateTimeOffset.UtcNow.AddHours(1), exists: false, default));
        await store.DestroyAsync(state.Id, default);
        Assert.Null(await store.SaveAsync(State(state.Id), DateTimeOffset.UtcNow.AddHours(1), exists: true, default));
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task AFileStoreRefusesAFileWhoseContentNamesAnotherSession()
    {
        var store = new FileSessionStore(_directory, TimeSpan.FromHours(2));
        var a = State();
        var b = Session.NewId();
        await store.SaveAsync(a, DateTimeOffset.UtcNow.AddHours(1), exists: false, default);
        File.Copy(Path.Combine(_directory, a.Id), Path.Combine(_directory, b));
        Assert.Null(await store.LoadAsync(b, default));
    }

    [Fact]
    public async Task GarbageCollectionDeletesOnlyExpiredSessionFiles()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new FileSessionStore(_directory, TimeSpan.FromMinutes(120), time);
        var old = State();
        var fresh = State();
        await store.SaveAsync(old, DateTimeOffset.UtcNow.AddHours(1), exists: false, default);
        await store.SaveAsync(fresh, DateTimeOffset.UtcNow.AddHours(1), exists: false, default);
        File.SetLastWriteTimeUtc(Path.Combine(_directory, old.Id), DateTime.UtcNow.AddMinutes(-121));
        var abandoned = Path.Combine(_directory, ".tmp-" + Session.NewId());
        File.WriteAllText(abandoned, "{}");
        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddMinutes(-121));
        var other = Path.Combine(_directory, "keep.txt");
        File.WriteAllText(other, "not a session");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-30));

        // Too old to be read, before it is even collected.
        Assert.Null(await store.LoadAsync(old.Id, default));
        Assert.Equal(2, await store.CollectGarbageAsync(TimeSpan.FromMinutes(120), default));
        Assert.Equal(new[] { fresh.Id, "keep.txt" }.Order(), Directory.EnumerateFiles(_directory).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void TheLotteryHitsAboutAsOftenAsConfigured()
    {
        Assert.False(FileSessionStore.HitsLottery(0, 100));
        Assert.True(FileSessionStore.HitsLottery(100, 100));
        var hits = Enumerable.Range(0, 10_000).Count(static _ => FileSessionStore.HitsLottery(2, 100));
        Assert.InRange(hits, 100, 350);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The Redis store
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARedisStorePrefixesKeysAndNeverReadsAnotherKey()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration);
        var prefix = "laranet_m25_test_" + Guid.NewGuid().ToString("N") + ":";
        var db = redis.GetDatabase();
        var store = new RedisSessionStore(redis, prefix);
        var state = State();
        try
        {
            Assert.Equal(state.Id, await store.SaveAsync(state, DateTimeOffset.UtcNow.AddMinutes(5), exists: false, default));
            Assert.True(await db.KeyExistsAsync(prefix + state.Id));
            var ttl = await db.KeyTimeToLiveAsync(prefix + state.Id);
            Assert.InRange(ttl!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5.1));
            Assert.Equal("v", (await store.LoadAsync(state.Id, default))!.Data["k"]);

            // A tampered ID never becomes a key: not another prefix's, not a pattern.
            await db.StringSetAsync(prefix + "other", "{}");
            foreach (var tampered in new[] { "other", "*", state.Id + "x", "../" + state.Id, state.Id[..^1] + "*" })
            {
                Assert.Null(store.KeyOf(tampered));
                Assert.Null(await store.LoadAsync(tampered, default));
            }

            // Update only what exists; create only what does not.
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.SaveAsync(State(state.Id), DateTimeOffset.UtcNow.AddMinutes(5), exists: false, default));
            await store.DestroyAsync(state.Id, default);
            Assert.False(await db.KeyExistsAsync(prefix + state.Id));
            Assert.Null(await store.SaveAsync(State(state.Id), DateTimeOffset.UtcNow.AddMinutes(5), exists: true, default));
            Assert.False(await db.KeyExistsAsync(prefix + state.Id));

            // The content must name the key's session.
            var other = Session.NewId();
            await store.SaveAsync(State(), DateTimeOffset.UtcNow.AddMinutes(5), exists: false, default);
            await db.StringSetAsync(prefix + other, Core.Web.SessionSerializer.Serialize(State()));
            Assert.Null(await store.LoadAsync(other, default));
        }
        finally
        {
            foreach (var key in redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: prefix + "*"))
                await db.KeyDeleteAsync(key);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Regeneration on login with every store (session fixation)
    // ---------------------------------------------------------------------------------------------------------------

    public static TheoryData<string> Stores => ["memory", "file", "redis", "cache"];

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task RegeneratingOnLoginRetiresThePlantedIdWithEveryStore(string kind)
    {
        await using var redis = kind == "redis" ? await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration) : null;
        var prefix = "laranet_m25_fixation_" + Guid.NewGuid().ToString("N") + ":";
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                switch (kind)
                {
                    case "memory":
                        s.AddSessionStore(_ => new InMemorySessionStore());
                        break;
                    case "file":
                        s.AddFileSessions(_directory);
                        break;
                    case "redis":
                        s.AddRedisSessions(_ => redis!, prefix);
                        break;
                    case "cache":
                        s.AddCache(c => c.Default = "array");
                        s.AddCacheSessions();
                        break;
                }
            })
            .WithRoutes(r => r.Map(static router => router.Web().Group(static w =>
            {
                w.Get("/visit", static (_, request) =>
                {
                    request.Session().Put("user", "guest");
                    return ValueTask.FromResult(Response.Text(request.Session().Id));
                });
                w.Get("/login", static (_, request) =>
                {
                    request.Session().Regenerate();
                    request.Session().Put("user", "ada");
                    return ValueTask.FromResult(Response.Text(request.Session().Id));
                });
                w.Get("/who", static (_, request) => ValueTask.FromResult(Response.Text(request.Session().Get("user") ?? "none")));
            })))
            .Build();

        try
        {
            var (planted, cookie1) = await Get(app, "/visit", null);
            var (fresh, cookie2) = await Get(app, "/login", cookie1);
            Assert.NotEqual(planted, fresh);
            Assert.NotEqual(cookie1, cookie2);
            Assert.Equal("ada", (await Get(app, "/who", cookie2)).Body);
            // The planted cookie no longer reaches the signed-in session, or any session.
            Assert.Equal("none", (await Get(app, "/who", cookie1)).Body);
        }
        finally
        {
            if (redis is not null)
            {
                foreach (var key in redis.GetServer(redis.GetEndPoints()[0]).Keys(pattern: prefix + "*"))
                    await redis.GetDatabase().KeyDeleteAsync(key);
            }
        }
    }

    private static async Task<(string Body, string? Cookie)> Get(Application app, string path, string? cookie)
    {
        var request = M25Http.Create("GET", path, cookie is null ? null : [KeyValuePair.Create("Cookie", cookie)]);
        var response = await app.Kernel.HandleAsync(request, CancellationToken.None);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await response.WriteToAsync(context.Response, CancellationToken.None);
        var set = context.Response.Headers.SetCookie.Select(static c => c!.Split(';')[0]).FirstOrDefault(static c => c.StartsWith("laranet_session=", StringComparison.Ordinal));
        return (System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()), set ?? cookie);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Typed values and config/session.php
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TypedValuesRoundTripAsJsonThroughSourceGeneratedContexts()
    {
        var session = new Session(null, DateTimeOffset.UtcNow);
        session.Put("n", 42L);
        session.Put("ok", true);
        session.Put("ratio", 0.5);
        session.Put("cart", new JsonObject { ["items"] = new JsonArray(1, 2) }, M25JsonContext.Default.JsonNode);
        Assert.Equal(42, session.GetInteger("n"));
        Assert.True(session.GetBoolean("ok"));
        Assert.Equal(0.5, session.GetNumber("ratio"));
        Assert.Equal("""{"items":[1,2]}""", session.Get("cart"));
        Assert.Equal(2, session.Get("cart", M25JsonContext.Default.JsonNode)!["items"]!.AsArray().Count);

        // A value that is not what the caller expects is the default, never an exception or another type.
        session.Put("broken", "{not json");
        Assert.Null(session.Get("broken", M25JsonContext.Default.JsonNode));
        Assert.Null(session.GetInteger("ok"));
        session.Put("text", "plain");
        Assert.Throws<InvalidOperationException>(() => session.Push("text", "x"));
        Assert.Throws<OverflowException>(() => { session.Put("max", long.MaxValue); session.Increment("max"); });

        Assert.Equal("first", session.Remember("r", static () => "first"));
        Assert.Equal("first", session.Remember("r", static () => "second"));
        Assert.Equal("first", session.Pull("r", "default"));
        Assert.Equal("default", session.Pull("r", "default"));
    }

    [Fact]
    public void TheSessionConfigFileChoosesTheDriverAndCookieOptions()
    {
        var services = new ServiceCollection();
        services.AddWeb();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?>
        {
            ["session"] = new Dictionary<string, object?>
            {
                ["driver"] = "file",
                ["files"] = _directory,
                ["lifetime"] = 30L,
                ["cookie"] = "app_session",
                ["lottery"] = new List<object?> { 1L, 50L },
                ["secure"] = true,
                ["same_site"] = "strict",
            },
        }));
        SessionConfig.Apply(services);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<WebOptions>();
        Assert.Equal(TimeSpan.FromMinutes(30), options.IdleTimeout);
        Assert.Equal("app_session", options.SessionCookieName);
        Assert.Equal((1, 50), (options.SessionLotteryChances, options.SessionLotteryOutOf));
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, options.SecureCookies);
        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.Strict, options.SameSite);
        var store = Assert.IsType<FileSessionStore>(provider.GetRequiredService<ISessionStore>());
        Assert.Equal(Path.GetFullPath(_directory), store.Directory);

        var unknown = new ServiceCollection();
        unknown.AddWeb();
        unknown.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["session"] = new Dictionary<string, object?> { ["driver"] = "mongo" } }));
        Assert.Throws<InvalidOperationException>(() => SessionConfig.Apply(unknown));
    }

    // M25 review: Laravel's CacheBasedSessionHandler drivers keep sessions in the cache store of the driver's name, or
    // in session.store. Here a cache store registered under that name (an array store stands in for memcached).
    [Theory]
    [InlineData("memcached", null, "memcached")]
    [InlineData("dynamodb", null, "dynamodb")]
    [InlineData("apc", null, "apc")]
    [InlineData("memcached", "sessions", "sessions")]
    public async Task ACacheBackedDriverKeepsSessionsInTheCacheStoreItNames(string driver, string? storeKey, string storeName)
    {
        var services = new ServiceCollection();
        services.AddWeb();
        services.AddCache(c => c.AddArray(storeName).AddArray("other"));
        var session = new Dictionary<string, object?> { ["driver"] = driver };
        if (storeKey is not null)
            session["store"] = storeKey;
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["session"] = session }));
        SessionConfig.Apply(services);
        await using var provider = services.BuildServiceProvider();
        var store = Assert.IsType<CacheSessionStore>(provider.GetRequiredService<ISessionStore>());

        var state = State();
        Assert.Equal(state.Id, await store.SaveAsync(state, DateTimeOffset.UtcNow.AddHours(1), exists: false, default));
        Assert.Equal("v", (await store.LoadAsync(state.Id, default))!.Data["k"]);
        var cache = provider.GetRequiredService<CacheManager>();
        Assert.NotNull(await cache.Store(storeName).GetAsync<string>(state.Id));
        Assert.Null(await cache.Store("other").GetAsync<string>(state.Id));

        // Without a cache the driver cannot work: a clear error when the store is first resolved.
        var bare = new ServiceCollection();
        bare.AddWeb();
        bare.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["session"] = new Dictionary<string, object?> { ["driver"] = driver } }));
        SessionConfig.Apply(bare);
        await using var bareProvider = bare.BuildServiceProvider();
        Assert.Contains("no cache is registered", Assert.Throws<InvalidOperationException>(() => bareProvider.GetRequiredService<ISessionStore>()).Message, StringComparison.Ordinal);
    }

    [Theory]
    // Laravel's published file: 'secure' => env('SESSION_SECURE_COOKIE') (null), 'same_site' => 'lax'.
    [InlineData(null, "lax")]
    [InlineData(false, "lax")]
    [InlineData(false, "none")]
    [InlineData("false", null)]
    public void TheSessionConfigFileNeverLowersCookiePoliciesSetInCode(object? secure, string? sameSite)
    {
        var services = new ServiceCollection();
        services.AddWeb(o =>
        {
            o.SecureCookies = Microsoft.AspNetCore.Http.CookieSecurePolicy.Always;
            o.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict;
        });
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?>
        {
            ["session"] = new Dictionary<string, object?> { ["driver"] = "cookie", ["secure"] = secure, ["same_site"] = sameSite },
        }));
        SessionConfig.Apply(services);
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<WebOptions>();
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, options.SecureCookies);
        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.Strict, options.SameSite);
    }

    [Fact]
    public void TheSessionConfigFileTreatsNullAsNotSetAndMayLoosenOnlyTheDefaults()
    {
        static WebOptions Apply(Dictionary<string, object?> session)
        {
            var services = new ServiceCollection();
            services.AddWeb();
            services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["session"] = session }));
            SessionConfig.Apply(services);
            return services.BuildServiceProvider().GetRequiredService<WebOptions>();
        }

        var unset = Apply(new() { ["secure"] = null, ["same_site"] = null, ["lifetime"] = null, ["cookie"] = null });
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest, unset.SecureCookies);
        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.Lax, unset.SameSite);
        Assert.Equal("laranet_session", unset.SessionCookieName);
        // Over the defaults the file chooses, none included (a cross-site embed).
        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.None, Apply(new() { ["same_site"] = "none" }).SameSite);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, Apply(new() { ["secure"] = true }).SecureCookies);
    }
}
