using System.Buffers;
using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
using LaraNet.Mail;
using LaraNet.Tests.Mail;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// Allocation tests run alone: a test running alongside can tier up or grow a shared pool on the measuring thread.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class P1AllocationCollection
{
    public const string Name = "P1Allocation";
}

/// <summary>
/// P1 allocation regression tests for the performance fixes from the M12–M18 benchmark batch. Each figure is bytes
/// per operation on the measuring thread (<see cref="GC.GetAllocatedBytesForCurrentThread"/>): the minimum of three
/// rounds after a warm-up, so a one-time runtime allocation (a tier-up, a pool growing) in one round does not count.
/// The bounds are the Release figures with a margin; a Debug build compiles async state machines as classes and
/// allocates more, so these tests are skipped there (<see cref="ReleaseOnlyFactAttribute"/>).
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed partial class P1AllocationRegressionTests(ITestOutputHelper output)
{
    private const string AppKey = "base64:BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc=";
    private const int Warmup = 200;
    private const int Rounds = 3;

    private static long MeasurePerOp(int iterations, Action action)
    {
        // Measure what a production process runs. Any test application switches M19's testing hooks on for the whole
        // process for good, and they turn off fast paths (the session guard's guest path). This collection runs alone,
        // so nothing else sees them off meanwhile.
        // M25: whatever another test read from Context must not change what a request allocates here.
        using var isolated = LaraNet.Core.Logging.Context.IsolateForTests();
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            return MeasureWithoutHooks(iterations, action);
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }

    private static long MeasureWithoutHooks(int iterations, Action action)
    {
        for (var i = 0; i < Warmup; i++)
            action();
        var best = long.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < iterations; i++)
                action();
            best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / iterations);
        }
        return best;
    }

    // --------------------------------------------------------------------------------------------- M17 Auth

    [Authenticatable, HasApiTokens]
    public sealed partial class P1AuthUser
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? Password { get; set; }
        public string? RememberToken { get; set; }
        public string? ApiToken { get; set; }

        public P1AuthUser Copy() => new()
        {
            Id = Id, Name = Name, Email = Email, Password = Password,
            RememberToken = RememberToken, ApiToken = ApiToken,
        };
    }

    private sealed class LegacyUserProvider(P1AuthUser user) : ISessionUserProvider
    {
        public ValueTask<object?> FindAsync(string userId, IServiceProvider services, CancellationToken ct)
            => ValueTask.FromResult<object?>(userId == "1" ? user : null);
    }

    private sealed class StatelessUserProvider(IHasher hasher, P1AuthUser user) : UserProvider<P1AuthUser>(hasher)
    {
        public override ValueTask<P1AuthUser?> RetrieveByIdAsync(string identifier, CancellationToken ct = default)
            => ValueTask.FromResult<P1AuthUser?>(identifier == "1" ? user : null);

        public override ValueTask<P1AuthUser?> RetrieveByCredentialsAsync(IReadOnlyDictionary<string, string?> credentials, CancellationToken ct = default)
            => ValueTask.FromResult<P1AuthUser?>(null);

        protected override ValueTask SaveAsync(P1AuthUser u, CancellationToken ct) => ValueTask.CompletedTask;
    }

    [ReleaseOnlyFact]
    public void M17_SessionGuard_Guest_And_SignedIn_Allocation_Delta_Against_M9_Is_Bounded()
    {
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var ada = new P1AuthUser { Id = 1, Name = "Ada", Email = "ada@example.com" };

        using var m9App = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddAppKey(AppKey);
                s.AddSingleton<ISessionUserProvider>(new LegacyUserProvider(ada));
            })
            .WithRoutes(r => r.Map(router => router.Web().Group(web =>
            {
                web.Get("/home", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AuthUser>()?.Name ?? "guest")));
                web.Post("/login", (_, req) =>
                {
                    req.Login(ada, "1");
                    return ValueTask.FromResult(Response.Text("ok"));
                });
            })))
            .Build();

        using var m17App = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddAppKey(AppKey);
                s.AddAuth(o => o.Provider("users", new StatelessUserProvider(hasher, ada)).SessionGuard("web"));
            })
            .WithRoutes(r => r.Map(router => router.Web().Group(web =>
            {
                web.Get("/home", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AuthUser>()?.Name ?? "guest")));
                web.Post("/login", async (_, req) =>
                {
                    await req.Auth().LoginAsync(ada);
                    return Response.Text("ok");
                });
            })))
            .Build();

        // Obtain signed-in session cookies for each app
        var m9Cookie = SignInAndGetCookie(m9App);
        var m17Cookie = SignInAndGetCookie(m17App);

        var m9Guest = MeasurePerOp(256, () =>
        {
            var resp = m9App.Kernel.HandleAsync(Request.Create("GET", "/home"), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, resp.StatusCode);
        });
        var m17Guest = MeasurePerOp(256, () =>
        {
            var resp = m17App.Kernel.HandleAsync(Request.Create("GET", "/home"), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, resp.StatusCode);
        });

        var m9Headers = new Dictionary<string, string> { ["Cookie"] = m9Cookie };
        var m17Headers = new Dictionary<string, string> { ["Cookie"] = m17Cookie };

        var m9SignedIn = MeasurePerOp(256, () =>
        {
            var resp = m9App.Kernel.HandleAsync(Request.Create("GET", "/home", headers: m9Headers), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, resp.StatusCode);
        });
        var m17SignedIn = MeasurePerOp(256, () =>
        {
            var resp = m17App.Kernel.HandleAsync(Request.Create("GET", "/home", headers: m17Headers), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, resp.StatusCode);
        });

        var guestDelta = m17Guest - m9Guest;
        var signedInDelta = m17SignedIn - m9SignedIn;
        output.WriteLine($"M17 SessionGuard guest: M9={m9Guest} B, M17={m17Guest} B, delta={guestDelta} B");
        output.WriteLine($"M17 SessionGuard signed-in: M9={m9SignedIn} B, M17={m17SignedIn} B, delta={signedInDelta} B");

        // Before P1, on this test's harness: guest +1,096 B, signed in +2,347 B.
        Assert.True(guestDelta <= 256, $"Guest session guard delta {guestDelta} B exceeded 256 B bound.");
        Assert.True(signedInDelta <= 1_536, $"Signed-in session guard delta {signedInDelta} B exceeded 1,536 B bound.");
    }

    private static string SignInAndGetCookie(Application app)
    {
        var get = app.Kernel.HandleAsync(Request.Create("GET", "/home"), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var cookieHeader = ExtractCookies(get);
        var csrf = ExtractCookieValue(get, "XSRF-TOKEN");
        var postHeaders = new Dictionary<string, string>
        {
            ["Cookie"] = cookieHeader,
            ["X-XSRF-TOKEN"] = Uri.UnescapeDataString(csrf),
        };
        var login = app.Kernel.HandleAsync(Request.Create("POST", "/login", headers: postHeaders), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Assert.Equal(200, login.StatusCode);
        return ExtractCookies(login);
    }

    private static string ExtractCookies(Response response)
    {
        var pairs = new List<string>();
        foreach (var value in response.Cookies)
        {
            var semi = value.IndexOf(';');
            pairs.Add(semi >= 0 ? value[..semi] : value);
        }
        return string.Join("; ", pairs);
    }

    private static string ExtractCookieValue(Response response, string cookieName)
    {
        var prefix = cookieName + "=";
        foreach (var value in response.Cookies)
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                var semi = value.IndexOf(';');
                return (semi >= 0 ? value[..semi] : value)[prefix.Length..];
            }
        }
        throw new InvalidOperationException($"Cookie {cookieName} not found.");
    }

    [ReleaseOnlyFact]
    public async Task M17_TokenGuard_And_SanctumGuard_Allocation_Is_Bounded()
    {
        const string apiToken = "ada-api-token-0123456789";
        var hasher = new HashManager(new HashingOptions { BcryptRounds = 4 });
        var users = new InMemoryUserProvider<P1AuthUser>(hasher,
        [
            new P1AuthUser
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
                router.Get("/api/token", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AuthUser>()!.Name)), Requires.Auth("api"));
                router.Get("/api/sanctum", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1AuthUser>()!.Name)), Requires.Auth("sanctum"));
            }))
            .Build();

        var created = await app.Services.GetRequiredService<PersonalAccessTokens>().CreateTokenAsync("users", "1", "bench");
        var tokenHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + apiToken };
        var sanctumHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + created.PlainTextToken };

        var tokenAlloc = MeasurePerOp(256, () =>
        {
            var resp = app.Kernel.HandleAsync(Request.Create("GET", "/api/token", headers: tokenHeaders), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, resp.StatusCode);
        });
        var sanctumAlloc = MeasurePerOp(256, () =>
        {
            var resp = app.Kernel.HandleAsync(Request.Create("GET", "/api/sanctum", headers: sanctumHeaders), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, resp.StatusCode);
        });

        output.WriteLine($"M17 TokenGuard={tokenAlloc} B, SanctumGuard={sanctumAlloc} B");
        // Before P1: 2,960 B and 3,200 B on this harness.
        Assert.True(tokenAlloc <= 2_000, $"TokenGuard allocated {tokenAlloc} B (bound 2,000 B).");
        Assert.True(sanctumAlloc <= 2_000, $"SanctumGuard allocated {sanctumAlloc} B (bound 2,000 B).");
    }

    // --------------------------------------------------------------------------------------------- M15 Validation

    public sealed record P1CreateIssueRequest(string Title, string? Description, string Priority) : IFormRequest
    {
        private static readonly IReadOnlyDictionary<string, string> CustomMessages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["title.required"] = "Title is required.",
            ["title"] = "Title must be between 3 and 120 characters.",
            ["description"] = "Description may not exceed 2000 characters.",
            ["priority"] = "Priority must be low, normal, or high.",
        };

        public RuleSet Rules() => new()
        {
            ["title"] = "required|string|between:3,120",
            ["description"] = "nullable|string|max:2000",
            ["priority"] = ["required", Rule.In("low", "normal", "high")],
        };

        public IReadOnlyDictionary<string, string> Messages() => CustomMessages;

        public void PrepareForValidation(ValidationArray data)
        {
            if (data["title"] is string title)
                data.Set("title", title.Trim());
        }
    }

    [ReleaseOnlyFact]
    public void M15_Validation_Passing_And_Failing_Allocation_Is_Bounded()
    {
        var valid = new P1CreateIssueRequest("Fix the login redirect", "Steps: sign in, open a draft, press back.", "high");
        var invalid = new P1CreateIssueRequest("  ", null, "urgent");

        var passAlloc = MeasurePerOp(256, () =>
        {
            var errors = FormValidation.Run(valid, ValidationMessages.Default);
            Assert.Null(errors);
        });
        var failAlloc = MeasurePerOp(256, () =>
        {
            var errors = FormValidation.Run(invalid, ValidationMessages.Default);
            Assert.NotNull(errors);
        });

        output.WriteLine($"M15 Validation passing={passAlloc} B, failing={failAlloc} B");
        // Before P1: 7,616 B passing and 19,312 B failing. Rules() itself, which runs on every call, is 616 B of each.
        Assert.True(passAlloc <= 2_000, $"Passing validation allocated {passAlloc} B (bound 2,000 B).");
        Assert.True(failAlloc <= 4_000, $"Failing validation allocated {failAlloc} B (bound 4,000 B).");
    }

    // --------------------------------------------------------------------------------------------- M14 Localization

    [ReleaseOnlyFact]
    public void M14_Localization_Plural_And_Streaming_View_Allocation_Is_Bounded()
    {
        var options = new TranslatorOptions();
        options.AddLines(new Dictionary<string, string>
        {
            ["messages.posts.by"] = ":title by :author",
            ["messages.posts.count"] = "{0} No posts|{1} :count post|[2,*] :count posts",
        }, "en");
        options.AddLines(new Dictionary<string, string>
        {
            ["messages.posts.by"] = ":title por :author",
            ["messages.posts.count"] = "{0} Sem artigos|{1} :count artigo|[2,*] :count artigos",
        }, "pt");
        var translator = options.Build();

        var pluralEn = MeasurePerOp(256, () =>
        {
            var s = translator.Choice("messages.posts.count", 12L, [], "en");
            Assert.Equal("12 posts", s);
        });
        var pluralPt = MeasurePerOp(256, () =>
        {
            var s = translator.Choice("messages.posts.count", 12L, [], "pt");
            Assert.Equal("12 artigos", s);
        });
        var placeholderEn = MeasurePerOp(256, () =>
        {
            var s = translator.Get("messages.posts.by", [("title", "Hello world"), ("author", "Ada")], "en");
            Assert.Equal("Hello world by Ada", s);
        });

        // 100-row streaming @lang into HtmlWriter (reused buffer): zero intermediate strings
        var buffer = new ArrayBufferWriter<byte>(8192);
        var lang = new Lang(translator, "en");
        var titles = Enumerable.Range(0, 100).Select(i => $"Post title {i} & <tag>").ToArray();
        var authors = Enumerable.Range(0, 100).Select(i => $"Author {i}").ToArray();

        var stream100 = MeasurePerOp(64, () =>
        {
            buffer.Clear();
            var writer = new HtmlWriter(buffer);
            for (var i = 0; i < 100; i++)
                lang.WriteGetTo(ref writer, "messages.posts.by", [("title", titles[i]), ("author", authors[i])]);
        });

        output.WriteLine($"M14 Plural en={pluralEn} B, pt={pluralPt} B, Placeholder={placeholderEn} B, 100-row @lang stream={stream100} B");
        Assert.True(pluralEn <= 160, $"Plural (en) allocated {pluralEn} B (bound 160 B).");
        Assert.True(pluralPt <= 160, $"Plural (pt) allocated {pluralPt} B (bound 160 B).");
        Assert.True(stream100 <= 256, $"100-row @lang stream allocated {stream100} B (bound 256 B).");
    }

    // --------------------------------------------------------------------------------------------- M12 Broadcasting

    [ReleaseOnlyFact]
    public async Task M12_Broadcasting_Connection_State_And_Large_Frame_Allocation_Is_Bounded()
    {
        // What P1 changed for broadcasting is per connection and per frame, not per delivery: a connection's channel set
        // and a confirmed subscription's held-frame list are only allocated when needed, and a text frame over 1 KB is
        // encoded straight into the frame. (The write loop is unchanged: the per-delivery cost was the same before and
        // after on one harness, so P1 makes no per-delivery claim.)
        var serverOptions = new BroadcastServerOptions();
        serverOptions.Apps.Add(new BroadcastApplication { Id = "1", Key = "k", Secret = "s" });
        await using var server = new BroadcastServer(serverOptions);
        var app = server.Options.Apps[0];

        var bare = MeasurePerOp(256, () => _ = new ServerConnection(server, app, null, Stream.Null, static () => { }));
        var subscribed = MeasurePerOp(256, () =>
        {
            var connection = new ServerConnection(server, app, null, Stream.Null, static () => { });
            connection.AddChannel("orders");
            new ChannelSubscription(connection, new PhpArray(), 0).Confirm(static () => { });
        });
        var subscribeCost = subscribed - bare;

        var payload = "{\"event\":\"bench\",\"data\":\"" + new string('x', 4000) + "\",\"channel\":\"orders\"}";
        var frameLength = WebSocketProtocol.TextFrame(payload).Length;
        var frame = MeasurePerOp(256, () => _ = WebSocketProtocol.TextFrame(payload));
        var frameOverhead = frame - (frameLength + 24); // one byte[]: its length plus the array header

        output.WriteLine($"M12 connection={bare} B, subscribe one channel and confirm={subscribeCost} B, 4 KB text frame={frame} B (frame {frameLength} B, overhead {frameOverhead} B)");
        // Before P1: 1,615 B per connection, 392 B to subscribe, and two arrays (8,152 B) for a 4 KB frame.
        Assert.True(bare <= 1_560, $"A connection allocated {bare} B (bound 1,560 B).");
        Assert.True(subscribeCost <= 272, $"Subscribing a connection to one channel allocated {subscribeCost} B (bound 272 B).");
        Assert.True(frameOverhead <= 8, $"A 4 KB text frame allocated {frameOverhead} B beyond the frame itself (bound 8 B).");
    }

    // --------------------------------------------------------------------------------------------- M18 Mail Rendering

    [ReleaseOnlyFact]
    public void M18_Mail_MarkdownRender_Allocation_Is_Bounded()
    {
        using var services = MailTestServices.Build();
        var order = new OrderShippedModel(1042, "Ana & Bob", "https://shop.example.com/orders/1042",
            [new OrderItem("Book <one>", 1, "$10.00"), new OrderItem("Pen", 3, "$3.00")], "Thanks for *shopping*!");

        var renderAlloc = MeasurePerOp(16, () =>
        {
            var html = new OrderShipped(order).Render(services);
            Assert.Contains("style=\"box-sizing: border-box;", html);
        });

        output.WriteLine($"M18 OrderShipped.Render={renderAlloc} B ({renderAlloc / 1024.0:F1} KB)");
        // Before P1: 819 KB on Linux (694.1 KB in the macOS BenchmarkDotNet run); about 443 KB with the compiled stylesheet cache.
        Assert.True(renderAlloc <= 500 * 1024, $"Mail Render allocated {renderAlloc / 1024.0:F1} KB (bound 500 KB).");
    }
}
