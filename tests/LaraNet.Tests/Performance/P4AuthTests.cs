using System.Threading.Tasks.Sources;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// P4 (M17 revise item): the per-request cost of the guards, and what sharing a provider across requests must not
/// break. The allocation tests follow P1's rules (<see cref="P1AllocationRegressionTests"/>): Release only, alone in
/// the <see cref="P1AllocationCollection"/>, the minimum of warmed-up rounds, bounds between the new figure and the old.
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P4AuthTests(ITestOutputHelper output)
{
    private const string AppKey = "base64:BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc=";

    // ------------------------------------------------------------------------------------------- shared helpers

    private static long MeasurePerOp(int iterations, Action action) => MeasurePerOp(iterations, action, processWide: false);

    // processWide: a request whose lookups wait finishes part of its work on a thread-pool thread, which the
    // measuring thread's counter does not see; the collection runs alone, so the process-wide counter is close.
    private static long MeasurePerOp(int iterations, Action action, bool processWide)
    {
        // M25: whatever another test read from Context must not change what a request allocates here.
        using var isolated = LaraNet.Core.Logging.Context.IsolateForTests();
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            for (var i = 0; i < 200; i++)
                action();
            var best = long.MaxValue;
            for (var round = 0; round < 3; round++)
            {
                var before = processWide ? GC.GetTotalAllocatedBytes(precise: true) : GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                    action();
                var after = processWide ? GC.GetTotalAllocatedBytes(precise: true) : GC.GetAllocatedBytesForCurrentThread();
                best = Math.Min(best, (after - before) / iterations);
            }
            return best;
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }

    /// <summary>
    /// A lookup that is still pending when the request's call returns, as a database query is, so every async step
    /// above it has to wait too. <see cref="Deferred.Run"/> then completes the pending lookups on the measuring thread.
    /// </summary>
    private sealed class DeferredPending<T>(T result) : IValueTaskSource<T>, Deferred.ICompletable
    {
        private bool _done;
        private Action<object?>? _continuation;
        private object? _state;

        public static ValueTask<T> Of(T result) => new(new DeferredPending<T>(result), 0);

        public T GetResult(short token) => result;

        public ValueTaskSourceStatus GetStatus(short token) => _done ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _continuation = continuation;
            _state = state;
            Deferred.Waiting.Add(this);
        }

        public void Complete()
        {
            _done = true;
            _continuation!(_state);
        }
    }

    private static class Deferred
    {
        public interface ICompletable
        {
            void Complete();
        }

        [ThreadStatic] private static List<ICompletable>? t_waiting;

        // One list per thread, reused, so the measurement does not count it.
        public static List<ICompletable> Waiting => t_waiting ??= new List<ICompletable>(4);

        /// <summary>Runs one request whose lookups are pending, then completes them on this thread.</summary>
        public static Response Run(Application app, Request request)
        {
            var pending = app.Kernel.HandleAsync(request, CancellationToken.None);
            while (Waiting.Count > 0)
            {
                var next = Waiting[0];
                Waiting.RemoveAt(0);
                next.Complete();
            }
            return pending.AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed class WaitingLegacyProvider(P1AllocationRegressionTests.P1AuthUser user) : ISessionUserProvider
    {
        public ValueTask<object?> FindAsync(string userId, IServiceProvider services, CancellationToken ct)
            => DeferredPending<object?>.Of(userId == "1" ? user : null);
    }

    private sealed class WaitingProvider(IHasher hasher, P1AllocationRegressionTests.P1AuthUser user)
        : UserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher)
    {
        public override ValueTask<P1AllocationRegressionTests.P1AuthUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
            => DeferredPending<P1AllocationRegressionTests.P1AuthUser?>.Of(identifier == "1" ? user : null);

        public override ValueTask<P1AllocationRegressionTests.P1AuthUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
            => ValueTask.FromResult<P1AllocationRegressionTests.P1AuthUser?>(null);

        protected override ValueTask SaveAsync(P1AllocationRegressionTests.P1AuthUser u, CancellationToken ct) => ValueTask.CompletedTask;
    }

    private static Dictionary<string, string> SignIn(Application app)
    {
        var get = app.Kernel.HandleAsync(Request.Create("GET", "/home"), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var csrf = Uri.UnescapeDataString(CookieValue(get, "XSRF-TOKEN"));
        var login = app.Kernel.HandleAsync(Request.Create("POST", "/login", headers: new Dictionary<string, string>
        {
            ["Cookie"] = CookieHeader(get),
            ["X-XSRF-TOKEN"] = csrf,
        }), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Assert.Equal(200, login.StatusCode);
        return new Dictionary<string, string> { ["Cookie"] = CookieHeader(login) };
    }

    private static string CookieHeader(Response response)
        => string.Join("; ", response.Cookies.Select(static c => c.Split(';')[0]));

    private static string CookieValue(Response response, string name)
        => response.Cookies.Select(static c => c.Split(';')[0]).First(c => c.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];

    private static string Body(Response response) => response.TextBody ?? string.Empty;

    // ------------------------------------------------------------------------------------------- allocations

    [ReleaseOnlyFact]
    public void Signed_in_request_whose_provider_waits_takes_one_async_step_over_M9()
    {
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var ada = new P1AllocationRegressionTests.P1AuthUser { Id = 1, Name = "Ada", Email = "ada@example.com" };

        using var m9 = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddAppKey(AppKey);
                s.AddSingleton<ISessionUserProvider>(new WaitingLegacyProvider(ada));
            })
            .WithRoutes(r => r.Map(router => router.Web().Group(web =>
            {
                web.Get("/home", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()?.Name ?? "guest")));
                web.Post("/login", (_, req) =>
                {
                    req.Login(ada, "1");
                    return ValueTask.FromResult(Response.Text("ok"));
                });
            })))
            .Build();
        using var m17 = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddAppKey(AppKey);
                s.AddAuth(o => o.Provider("users", new WaitingProvider(hasher, ada)).SessionGuard("web"));
            })
            .WithRoutes(r => r.Map(router => router.Web().Group(web =>
            {
                web.Get("/home", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()?.Name ?? "guest")));
                web.Post("/login", async (_, req) =>
                {
                    await req.Auth().LoginAsync(ada);
                    return Response.Text("ok");
                });
            })))
            .Build();

        var m9Cookie = SignIn(m9);
        var m17Cookie = SignIn(m17);
        long Measure(Application app, Dictionary<string, string> headers) => MeasurePerOp(1024, () =>
        {
            var response = Deferred.Run(app, Request.Create("GET", "/home", headers: headers));
            if (response.TextBody != "Ada")
                throw new InvalidOperationException("The signed-in user was not restored.");
        }, processWide: false);

        var m9Bytes = Measure(m9, m9Cookie);
        var m17Bytes = Measure(m17, m17Cookie);
        var delta = m17Bytes - m9Bytes;
        output.WriteLine($"Signed in, provider waits: M9={m9Bytes} B, M17={m17Bytes} B, delta={delta} B");
        // The part of the request on the measuring thread (the session's save finishes on another one): before P4,
        // +987 to +992 B over M9 (the web group's restore, the guard's UserAsync and the provider adapter each kept an
        // async state machine); after, +904 B (the web group awaits the provider's lookup itself). Most of what is
        // left is the session's larger payload (Laravel's login_web_<sha1> key), not the guard: see the P4 record.
        Assert.True(delta <= 944, $"Signed-in delta with a waiting provider {delta} B exceeded 944 B.");
    }

    [ReleaseOnlyFact]
    public async Task Token_and_Sanctum_guards_read_the_bearer_token_in_place()
    {
        const string apiToken = "ada-api-token-0123456789";
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var users = new InMemoryUserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher,
        [
            new P1AllocationRegressionTests.P1AuthUser
            {
                Id = 1, Name = "Ada", Email = "ada@example.com",
                ApiToken = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiToken))),
            },
        ], static u => u.Copy(), static (u, k) => k switch { "email" => u.Email, "api_token" => u.ApiToken, _ => null });
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddAppKey(AppKey);
                s.AddAuth(o =>
                {
                    o.Provider("users", users).TokenGuard("api", hash: true).SanctumGuard();
                    o.DefaultGuard = "api";
                    o.Sanctum.Guards.Clear();
                });
                s.AddSanctum();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/api/token", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name)), Requires.Auth("api"));
                router.Get("/api/sanctum", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name)), Requires.Auth("sanctum"));
            }))
            .Build();
        var created = await app.Services.GetRequiredService<PersonalAccessTokens>().CreateTokenAsync("users", "1", "bench");
        var tokenHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiToken };
        var sanctumHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + created.PlainTextToken };

        var token = MeasurePerOp(256, () =>
            Assert.Equal(200, app.Kernel.HandleAsync(Request.Create("GET", "/api/token", headers: tokenHeaders), CancellationToken.None).GetAwaiter().GetResult().StatusCode));
        var sanctum = MeasurePerOp(256, () =>
            Assert.Equal(200, app.Kernel.HandleAsync(Request.Create("GET", "/api/sanctum", headers: sanctumHeaders), CancellationToken.None).GetAwaiter().GetResult().StatusCode));
        output.WriteLine($"TokenGuard={token} B, SanctumGuard={sanctum} B");
        // P1's harness: before P4 1,728 B and 1,736 B; after 1,592 B and 1,608 B (no copy of the plain token, no
        // dictionary enumerator in the in-memory provider).
        Assert.True(token <= 1_664, $"TokenGuard allocated {token} B (bound 1,664 B).");
        Assert.True(sanctum <= 1_664, $"SanctumGuard allocated {sanctum} B (bound 1,664 B).");
    }

    [ReleaseOnlyFact]
    public void Argon2_reuses_its_memory_block()
    {
        var password = "correct horse battery staple"u8.ToArray();
        var salt = "somesaltsomesalt"u8.ToArray();
        var tag = new byte[32];
        // 4 MiB: big enough that a new block per call dominates, small enough to run quickly.
        var perCall = MeasurePerOp(8, () => Argon2.Hash(Argon2Type.Argon2id, Argon2.Version13, password, salt, 4096, 1, 1, tag));
        output.WriteLine($"Argon2id m=4096 KiB: {perCall} B per hash");
        // Before P4: 4,194,328 B (the block); after: 0 B.
        Assert.True(perCall <= 64 * 1024, $"Argon2id allocated {perCall} B per hash (bound 64 KiB).");
    }

    // ------------------------------------------------------------------------------------------- argon2 correctness

    [Fact]
    public void Argon2_gives_the_RFC_9106_tag_with_reused_and_resized_blocks()
    {
        var password = Enumerable.Repeat((byte)1, 32).ToArray();
        var salt = Enumerable.Repeat((byte)2, 16).ToArray();
        var secret = Enumerable.Repeat((byte)3, 8).ToArray();
        var ad = Enumerable.Repeat((byte)4, 12).ToArray();
        var expected = Convert.FromBase64String("DWQN9Y14dmwIwDejSotTydAe8EUtdbZetSUg6WsB5lk=");
        var other = new byte[32];
        for (var round = 0; round < 3; round++)
        {
            var tag = new byte[32];
            Argon2.Hash(Argon2Type.Argon2id, Argon2.Version13, password, salt, 32, 3, 4, tag, secret, ad);
            Assert.Equal(expected, tag);
            // Other sizes in between, so the next RFC hash may get a block another hash wrote (and cleared).
            Argon2.Hash(Argon2Type.Argon2d, Argon2.Version13, salt, salt, 64 + round * 8, 2, 2, other);
            Argon2.Hash(Argon2Type.Argon2i, Argon2.Version10, salt, salt, 32, 1, 1, other);
        }
        // A password hash made before P4's pool still verifies.
        var hasher = new HashManager(new HashingOptions()).Driver("argon2id");
        var made = hasher.Make("secret-password");
        Assert.True(hasher.Check("secret-password", made));
        Assert.False(hasher.Check("wrong-password", made));
    }

    [Fact]
    public void Argon2_keeps_only_cleared_blocks()
    {
        var tag = new byte[32];
        Argon2.Hash(Argon2Type.Argon2id, Argon2.Version13, "password"u8, "somesaltsomesalt"u8, 64, 1, 1, tag);
        Assert.True(Argon2.BlockPool.RetainedBlocksAreClear(), "a retained Argon2 block still holds password-derived data");
        Assert.True(Argon2.BlockPool.RetainedCount is > 0 and <= Argon2.BlockPool.Retained);
        // What a full collection does once the blocks have been idle for a minute (or memory is short).
        Argon2.BlockPool.Trim(force: true);
        Assert.Equal(0, Argon2.BlockPool.RetainedCount);
        Argon2.Hash(Argon2Type.Argon2id, Argon2.Version13, "password"u8, "somesaltsomesalt"u8, 64, 1, 1, tag);
        Assert.Equal(1, Argon2.BlockPool.RetainedCount);
    }

    [Fact]
    public async Task Argon2_concurrent_hashes_each_get_their_own_block()
    {
        var expected = Convert.FromBase64String("DWQN9Y14dmwIwDejSotTydAe8EUtdbZetSUg6WsB5lk=");
        var password = Enumerable.Repeat((byte)1, 32).ToArray();
        var salt = Enumerable.Repeat((byte)2, 16).ToArray();
        var secret = Enumerable.Repeat((byte)3, 8).ToArray();
        var ad = Enumerable.Repeat((byte)4, 12).ToArray();
        var tags = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            var tag = new byte[32];
            Argon2.Hash(Argon2Type.Argon2id, Argon2.Version13, password, salt, 32, 3, 4, tag, secret, ad);
            return tag;
        })));
        Assert.All(tags, tag => Assert.Equal(expected, tag));
    }

    // ------------------------------------------------------------------------------------------- shared providers

    /// <summary>A shared provider whose lookups wait until the test releases them, in an order the test picks.</summary>
    private sealed class GatedProvider(IHasher hasher, IReadOnlyDictionary<string, P1AllocationRegressionTests.P1AuthUser> users)
        : UserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher)
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _gates = new();

        public bool Gated { get; set; }

        public TaskCompletionSource Gate(string id) => _gates.GetOrAdd(id, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public override async ValueTask<P1AllocationRegressionTests.P1AuthUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
        {
            if (Gated)
                await Gate(identifier).Task.ConfigureAwait(false);
            return users.TryGetValue(identifier, out var user) ? user.Copy() : null;
        }

        public override ValueTask<P1AllocationRegressionTests.P1AuthUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
            => ValueTask.FromResult<P1AllocationRegressionTests.P1AuthUser?>(null);

        protected override ValueTask SaveAsync(P1AllocationRegressionTests.P1AuthUser u, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Concurrent_signed_in_requests_on_a_shared_provider_never_see_each_others_user()
    {
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var users = new Dictionary<string, P1AllocationRegressionTests.P1AuthUser>
        {
            ["1"] = new() { Id = 1, Name = "Ada", Email = "ada@example.com" },
            ["2"] = new() { Id = 2, Name = "Grace", Email = "grace@example.com" },
        };
        var provider = new GatedProvider(hasher, users);
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddAppKey(AppKey);
                s.AddAuth(o => o.Provider("users", provider).SessionGuard("web"));
            })
            .WithRoutes(r => r.Map(router => router.Web().Group(web =>
            {
                web.Get("/home", static async (_, req) =>
                {
                    // Auth::user() and the request's user agree, and the guard does not read the user again.
                    var viaAuth = await req.Auth().UserAsync<P1AllocationRegressionTests.P1AuthUser>();
                    var viaRequest = req.GetUser<P1AllocationRegressionTests.P1AuthUser>();
                    Assert.Same(viaRequest, viaAuth);
                    return Response.Text((viaAuth?.Name ?? "guest") + "|" + await req.Auth().IdAsync());
                });
                web.Post("/login", static async (_, req) =>
                {
                    var id = req.Header("X-User")!;
                    var user = await req.Auth().Guard().Provider!.RetrieveByIdAsync(id);
                    await req.Auth().LoginAsync(user!);
                    return Response.Text("ok");
                });
            })))
            .Build();

        Dictionary<string, string> SignInAs(string id)
        {
            var get = app.Kernel.HandleAsync(Request.Create("GET", "/home"), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            var login = app.Kernel.HandleAsync(Request.Create("POST", "/login", headers: new Dictionary<string, string>
            {
                ["Cookie"] = CookieHeader(get),
                ["X-XSRF-TOKEN"] = Uri.UnescapeDataString(CookieValue(get, "XSRF-TOKEN")),
                ["X-User"] = id,
            }), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            Assert.Equal(200, login.StatusCode);
            return new Dictionary<string, string> { ["Cookie"] = CookieHeader(login) };
        }

        var ada = SignInAs("1");
        var grace = SignInAs("2");

        // 1. Both lookups wait at once; Grace's finishes first, then Ada's.
        provider.Gated = true;
        var adaRequest = app.Kernel.HandleAsync(Request.Create("GET", "/home", headers: ada), CancellationToken.None).AsTask();
        var graceRequest = app.Kernel.HandleAsync(Request.Create("GET", "/home", headers: grace), CancellationToken.None).AsTask();
        Assert.False(adaRequest.IsCompleted);
        Assert.False(graceRequest.IsCompleted);
        provider.Gate("2").SetResult();
        Assert.Equal("Grace|2", Body(await graceRequest));
        provider.Gate("1").SetResult();
        Assert.Equal("Ada|1", Body(await adaRequest));

        // 2. Many at once, interleaved by the thread pool.
        provider.Gated = false;
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
        {
            var asAda = i % 2 == 0;
            var response = await app.Kernel.HandleAsync(Request.Create("GET", "/home", headers: asAda ? ada : grace), CancellationToken.None);
            return (asAda, body: Body(response));
        })));
        Assert.All(results, r => Assert.Equal(r.asAda ? "Ada|1" : "Grace|2", r.body));
    }

    private sealed class CountingProvider(IHasher hasher, P1AllocationRegressionTests.P1AuthUser user)
        : UserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher)
    {
        public int Lookups;
        public bool Deleted { get; set; }

        public override ValueTask<P1AllocationRegressionTests.P1AuthUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Lookups);
            return ValueTask.FromResult(Deleted || identifier != "1" ? null : user.Copy());
        }

        public override ValueTask<P1AllocationRegressionTests.P1AuthUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
            => ValueTask.FromResult<P1AllocationRegressionTests.P1AuthUser?>(null);

        protected override ValueTask SaveAsync(P1AllocationRegressionTests.P1AuthUser u, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_session_whose_user_is_gone_asks_the_provider_once_and_is_a_guest()
    {
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var ada = new P1AllocationRegressionTests.P1AuthUser { Id = 1, Name = "Ada", Email = "ada@example.com" };
        var provider = new CountingProvider(hasher, ada);
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddAppKey(AppKey);
                s.AddAuth(o => o.Provider("users", provider).SessionGuard("web"));
            })
            .WithRoutes(r => r.Map(router => router.Web().Group(web =>
            {
                web.Get("/home", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()?.Name ?? "guest")));
                web.Post("/login", async (_, req) =>
                {
                    await req.Auth().LoginAsync(ada);
                    return Response.Text("ok");
                });
            })))
            .Build();
        var cookie = SignIn(app);

        provider.Lookups = 0;
        Assert.Equal("Ada", Body(await app.Kernel.HandleAsync(Request.Create("GET", "/home", headers: cookie), CancellationToken.None)));
        Assert.Equal(1, provider.Lookups);

        provider.Deleted = true;
        provider.Lookups = 0;
        Assert.Equal("guest", Body(await app.Kernel.HandleAsync(Request.Create("GET", "/home", headers: cookie), CancellationToken.None)));
        Assert.Equal(1, provider.Lookups);
    }

    [Fact]
    public async Task Concurrent_token_and_Sanctum_requests_never_see_each_others_user()
    {
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        static string Hash(string token) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
        var users = new InMemoryUserProvider<P1AllocationRegressionTests.P1AuthUser>(hasher,
        [
            new P1AllocationRegressionTests.P1AuthUser { Id = 1, Name = "Ada", Email = "ada@example.com", ApiToken = Hash("ada-token") },
            new P1AllocationRegressionTests.P1AuthUser { Id = 2, Name = "Grace", Email = "grace@example.com", ApiToken = Hash("grace-token") },
        ], static u => u.Copy(), static (u, k) => k switch { "email" => u.Email, "api_token" => u.ApiToken, _ => null });
        using var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddAppKey(AppKey);
                s.AddAuth(o =>
                {
                    o.Provider("users", users).TokenGuard("api", hash: true).SanctumGuard();
                    o.DefaultGuard = "api";
                    o.Sanctum.Guards.Clear();
                });
                s.AddSanctum();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/api/token", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name)), Requires.Auth("api"));
                router.Get("/api/sanctum", static (_, req) => ValueTask.FromResult(Response.Text(
                    req.GetUser<P1AllocationRegressionTests.P1AuthUser>()!.Name + "|" + ((PersonalAccessToken)req.CurrentAccessToken()!).Name)), Requires.Auth("sanctum"));
            }))
            .Build();
        var tokens = app.Services.GetRequiredService<PersonalAccessTokens>();
        var adaSanctum = (await tokens.CreateTokenAsync("users", "1", "ada-device")).PlainTextToken;
        var graceSanctum = (await tokens.CreateTokenAsync("users", "2", "grace-device")).PlainTextToken;

        var results = await Task.WhenAll(Enumerable.Range(0, 400).Select(i => Task.Run(async () =>
        {
            var asAda = i % 2 == 0;
            var sanctum = i % 4 >= 2;
            var bearer = sanctum ? (asAda ? adaSanctum : graceSanctum) : (asAda ? "ada-token" : "grace-token");
            var response = await app.Kernel.HandleAsync(Request.Create("GET", sanctum ? "/api/sanctum" : "/api/token",
                headers: new Dictionary<string, string> { ["Authorization"] = "Bearer " + bearer }), CancellationToken.None);
            var expected = sanctum ? (asAda ? "Ada|ada-device" : "Grace|grace-device") : (asAda ? "Ada" : "Grace");
            return (expected, body: Body(response));
        })));
        Assert.All(results, r => Assert.Equal(r.expected, r.body));
    }

    // ------------------------------------------------------------------------------------------- token parsing parity

    [Theory]
    [InlineData("Bearer abc", "abc")]
    [InlineData("bearer abc", "abc")]
    [InlineData("Basic x, Bearer abc", "abc")]
    [InlineData("Bearer abc, Basic x", "abc")]
    [InlineData("Bearer a Bearer b", "b")]
    [InlineData("Bearer ", "")]
    [InlineData("Basic abc", null)]
    [InlineData("", null)]
    // Review probes, checked against Laravel 12's bearerToken() (strripos, then strstr at the first comma).
    [InlineData("BEARER abc", "abc")]
    [InlineData("Bearer\tabc", null)]
    [InlineData("Bearer  abc ", " abc ")]
    [InlineData("xBearer abc", "abc")]
    [InlineData("Bearer abc,def,ghi", "abc")]
    [InlineData("Bearer a,Bearer b", "b")] // two Authorization headers, joined with a comma
    [InlineData("Bearer ,abc", "")]
    [InlineData("Bearer 1|\u00e9t\u00e9", "1|\u00e9t\u00e9")]
    [InlineData("Bearer\u00a0abc", null)]
    public void BearerToken_reads_Symfonys_bearer_token(string header, string? expected)
    {
        var request = Request.Create("GET", "/", headers: new Dictionary<string, string> { ["Authorization"] = header });
        Assert.Equal(expected, BasicCredentials.BearerToken(request));
        if (BasicCredentials.TryFindBearerToken(request, out var text, out var start, out var length))
            Assert.Equal(expected, text.Substring(start, length));
        else
            Assert.Null(expected);
    }

    [Theory]
    [InlineData("secret", true)]
    [InlineData("Secret", false)]
    [InlineData("", false)]
    public void Sanctum_matches_the_secret_against_its_stored_hash(string presented, bool matches)
    {
        var lower = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("secret"u8));
        Assert.Equal(matches, PersonalAccessTokens.MatchesSecret(lower, presented));
        // A stored hash that is not 64 lowercase hex digits is compared as text, as hash_equals does: an upper-case
        // copy of the right hash never matches, and neither does a truncated one.
        Assert.False(PersonalAccessTokens.MatchesSecret(lower.ToUpperInvariant(), presented));
        Assert.False(PersonalAccessTokens.MatchesSecret(lower[..63], presented));
    }

    // ------------------------------------------------------------------------------------------- review findings

    [Fact]
    public void Sanctum_never_matches_a_stored_token_without_a_hash()
    {
        // A custom store may give a row whose token column is null. Before the review this threw (a 500) where the
        // text comparison it replaced, like hash_equals, gave false (a 401).
        Assert.False(PersonalAccessTokens.MatchesSecret(null!, "secret"));
        Assert.False(PersonalAccessTokens.MatchesSecret(string.Empty, "secret"));
    }

    [Fact]
    public void Argon2_pool_keeps_at_most_its_byte_cap()
    {
        const int MiB = 1024 * 1024 / sizeof(ulong); // words in 1 MiB
        try
        {
            Argon2.BlockPool.Trim(force: true);
            // A block above the cap (a memory cost over 128 MiB) is never kept: before the review it was, with no
            // bound but MaxArgonMemory, twice over.
            Argon2.BlockPool.Return(GC.AllocateUninitializedArray<ulong>(129 * MiB));
            Assert.Equal(0, Argon2.BlockPool.RetainedCount);

            // Laravel's default, twice: exactly the cap.
            Argon2.BlockPool.Return(new ulong[64 * MiB]);
            Argon2.BlockPool.Return(new ulong[64 * MiB]);
            Assert.Equal(2, Argon2.BlockPool.RetainedCount);
            Assert.Equal(Argon2.BlockPool.MaxRetainedBytes, Argon2.BlockPool.RetainedBytes);

            // A new, larger memory cost: the old size makes room, the total stays within the cap.
            Argon2.BlockPool.Return(new ulong[96 * MiB]);
            Assert.Equal(1, Argon2.BlockPool.RetainedCount);
            Assert.True(Argon2.BlockPool.RetainedBytes <= Argon2.BlockPool.MaxRetainedBytes);
            Argon2.BlockPool.Return(new ulong[96 * MiB]);
            Assert.Equal(1, Argon2.BlockPool.RetainedCount);
            Assert.Equal(96L * 1024 * 1024, Argon2.BlockPool.RetainedBytes);

            // A smaller one next to it still fits.
            Argon2.BlockPool.Return(new ulong[32 * MiB]);
            Assert.Equal(2, Argon2.BlockPool.RetainedCount);
            Assert.Equal(Argon2.BlockPool.MaxRetainedBytes, Argon2.BlockPool.RetainedBytes);
        }
        finally
        {
            Argon2.BlockPool.Trim(force: true);
        }
    }
}
