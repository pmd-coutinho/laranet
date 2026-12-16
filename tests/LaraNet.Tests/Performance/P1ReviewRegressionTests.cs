using System.Net;
using System.Net.Sockets;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

/// <summary>
/// Regression tests for the behaviour the P1 performance work must keep (the P1 review's B1, M1, M2, M3 and m4): the
/// request's services are its real scope, every guard sets the request user, validation rules are read on every run,
/// and singleton user providers are built from the root provider.
/// </summary>
public sealed partial class P1ReviewRegressionTests(ITestOutputHelper output)
{
    private const string AppKey = "base64:4m4rGq0e3C1kM8hxv2a1+v6hL0k9sYdQ3c7lB5n8p2w=";
    private const string Password = "p1-secret";
    private static readonly HashManager Hasher = new(new HashingOptions { BcryptRounds = 4 });

    [Authenticatable, HasApiTokens]
    public sealed partial class P1ReviewUser
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? Password { get; set; }
        public string? RememberToken { get; set; }
        public string? ApiToken { get; set; }

        public P1ReviewUser Copy() => new() { Id = Id, Name = Name, Email = Email, Password = Password, RememberToken = RememberToken, ApiToken = ApiToken };
    }

    public sealed class ScopedMarker
    {
        public string? User { get; set; }
    }

    public interface IKeyedProbe
    {
        string Name { get; }
    }

    public sealed class KeyedProbe : IKeyedProbe
    {
        public string Name => "keyed";
    }

    /// <summary>A scoped service that takes the current-password verifier by constructor injection.</summary>
    public sealed class PasswordChecker(ICurrentPasswordVerifier verifier)
    {
        public bool Check(string password, string guard) => verifier.Check(password, guard);
    }

    /// <summary>An application's own guard, written against the public API only (it cannot call AuthManager.OnUser).</summary>
    public sealed class HeaderGuard(GuardContext context) : IGuard
    {
        private object? _user;
        private bool _resolved;

        public string Name => context.Name;
        public IUserProvider? Provider => context.Provider;
        public bool HasUser => _user is not null;

        public async ValueTask<object?> UserAsync()
        {
            if (_resolved)
                return _user;
            _resolved = true;
            var id = context.Request.Header("X-User");
            if (!string.IsNullOrEmpty(id) && Provider is { } provider)
                _user = await provider.RetrieveByIdAsync(id);
            return _user;
        }

        public ValueTask<bool> ValidateAsync(IReadOnlyDictionary<string, string?> credentials) => ValueTask.FromResult(false);

        public void SetUser(object user)
        {
            _user = user;
            _resolved = true;
        }

        public void ForgetUser() => _user = null;
    }

    private static InMemoryUserProvider<P1ReviewUser> Users() => new(Hasher,
        Enumerable.Range(1, 8).Select(static i => new P1ReviewUser
        {
            Id = i, Name = "u" + i, Email = $"u{i}@example.com", Password = Hasher.Make(Password),
            ApiToken = TokenGuard.Sha256("api-token-" + i),
        }).ToArray(),
        static u => u.Copy(),
        static (u, key) => key switch { "email" => u.Email, "api_token" => u.ApiToken, _ => null });

    private static Application BuildApp(Action<AuthOptions> providers, Action<IServiceCollection>? more = null,
        Action<IRouter>? routes = null, string? defaultGuard = null)
        => Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddHashing(o => o.BcryptRounds = 4);
                s.AddAppKey(AppKey);
                s.AddScoped<ScopedMarker>();
                s.AddScoped<PasswordChecker>();
                s.AddAuth(o =>
                {
                    providers(o);
                    o.SessionGuard("web").TokenGuard("api", hash: true);
                    o.Extend("hdr", static ctx => new HeaderGuard(ctx));
                    o.Guard(new GuardDefinition("hdr", "hdr", "users"));
                    if (defaultGuard is not null)
                        o.DefaultGuard = defaultGuard;
                });
                more?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.Get("/ping", static (_, _) => ValueTask.FromResult(Response.Text("pong")));
                router.Get("/hdr", static (_, req) => ValueTask.FromResult(Response.Text(req.GetUser<P1ReviewUser>()?.Id.ToString() ?? "no-user")), Requires.Auth("hdr"));
                routes?.Invoke(router);
            }))
            .Build();

    private static Task<Response> Send(Application app, string path, Dictionary<string, string>? headers = null)
        => app.Kernel.HandleAsync(Request.Create("GET", path, headers: headers), CancellationToken.None).AsTask();

    // ------------------------------------------------------------------------------------------------ B1

    [Fact]
    public async Task B1_handler_services_support_keyed_services()
    {
        var users = Users();
        using var app = BuildApp(o => o.Provider("users", _ => users),
            more: s => s.AddKeyedSingleton<IKeyedProbe, KeyedProbe>("k"),
            routes: r => r.Get("/keyed", static (sp, _) => ValueTask.FromResult(Response.Text(sp.GetKeyedService<IKeyedProbe>("k")?.Name ?? "null"))));

        var response = await Send(app, "/keyed");

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("keyed", response.TextBody);
    }

    [Fact]
    public async Task B1_request_services_is_the_request_scope_itself()
    {
        var users = Users();
        using var app = BuildApp(o => o.Provider("users", _ => users),
            routes: r => r.Get("/identity", static (sp, req) => ValueTask.FromResult(Response.Text(
                $"{ReferenceEquals(sp, req.Services)}|{ReferenceEquals(sp, sp.GetService<IServiceProvider>())}|{sp.GetType() == typeof(Request)}"))));

        var response = await Send(app, "/identity");

        Assert.Equal("True|True|False", response.TextBody);
    }

    [Fact]
    public async Task B1_a_captured_request_provider_never_resolves_another_requests_scope()
    {
        var users = Users();
        IServiceProvider? captured = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var app = BuildApp(o => o.Provider("users", _ => users), routes: r =>
        {
            r.Get("/capture", (sp, req) =>
            {
                sp.GetRequiredService<ScopedMarker>().User = req.Header("X-Who");
                captured = sp;
                return ValueTask.FromResult(Response.Text("captured"));
            });
            r.Get("/hold", async (sp, req) =>
            {
                sp.GetRequiredService<ScopedMarker>().User = req.Header("X-Who");
                entered.TrySetResult();
                await hold.Task;
                return Response.Text("held");
            });
        });

        // Over Kestrel, so the pooled Request objects are in play.
        var port = FreePort();
        using var cts = new CancellationTokenSource();
        var server = app.RunAsync(port, cts.Token);
        string outcome;
        try
        {
            await WaitUp(port);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using (var alice = new HttpRequestMessage(HttpMethod.Get, "/capture"))
            {
                alice.Headers.Add("X-Who", "alice");
                (await http.SendAsync(alice)).Dispose();
            }
            using var bobRequest = new HttpRequestMessage(HttpMethod.Get, "/hold");
            bobRequest.Headers.Add("X-Who", "bob");
            var bob = http.SendAsync(bobRequest);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            try
            {
                var marker = captured!.GetService(typeof(ScopedMarker)) as ScopedMarker;
                outcome = marker is null ? "null" : "resolved:" + marker.User;
            }
            catch (ObjectDisposedException)
            {
                outcome = nameof(ObjectDisposedException);
            }
            hold.TrySetResult();
            (await bob).Dispose();
        }
        finally
        {
            hold.TrySetResult();
            await cts.CancelAsync();
            try
            {
                await server;
            }
            catch (OperationCanceledException)
            {
            }
        }

        output.WriteLine("alice's captured provider, used during bob's request: " + outcome);
        Assert.Equal(nameof(ObjectDisposedException), outcome);
    }

    // ------------------------------------------------------------------------------------------------ m4

    [Fact]
    public async Task M4_a_constructor_injected_current_password_verifier_reads_the_requests_guard()
    {
        var users = Users();
        using var app = BuildApp(o => o.Provider("users", _ => users), routes: r =>
            r.Get("/check", static (sp, _) => ValueTask.FromResult(Response.Text(
                $"{sp.GetRequiredService<PasswordChecker>().Check(Password, "api")}|{sp.GetRequiredService<PasswordChecker>().Check("wrong", "api")}")),
                Requires.Auth("api")));

        var response = await Send(app, "/check", new Dictionary<string, string> { ["Authorization"] = "Bearer api-token-3" });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("True|False", response.TextBody);
    }

    // ------------------------------------------------------------------------------------------------ M1

    [Theory]
    [InlineData(null)]
    [InlineData("hdr")]
    public async Task M1_a_custom_guard_sets_the_request_user_whether_or_not_it_is_the_default(string? defaultGuard)
    {
        var users = Users();
        using var app = BuildApp(o => o.Provider("users", _ => users), defaultGuard: defaultGuard);

        var response = await Send(app, "/hdr", new Dictionary<string, string> { ["X-User"] = "7" });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("7", response.TextBody);
    }

    // ------------------------------------------------------------------------------------------------ M2

    public static class Tenant
    {
        public static readonly AsyncLocal<string[]?> Plans = new();
        public static string[] Current => Plans.Value ?? ["basic"];
    }

    public sealed record TenantPlanForm(string Plan) : IFormRequest
    {
        public RuleSet Rules() => new()
        {
            ["plan"] = ["required", Rule.In(Tenant.Current)],
        };
    }

    public static class Limits
    {
        public static int MaxTitle { get; set; } = 5;
    }

    public sealed record LimitedTitleForm(string Title) : IFormRequest
    {
        public RuleSet Rules() => new()
        {
            ["title"] = "required|string|max:" + Limits.MaxTitle,
        };
    }

    [Fact]
    public async Task M2_rules_that_read_ambient_state_follow_it_on_every_run()
    {
        // Each tenant runs in its own async flow, as two requests do.
        string? A(string plan) => FormValidation.Run(new TenantPlanForm(plan), ValidationMessages.Default) is null ? "pass" : "fail";
        var tenantA = await Task.Run(() =>
        {
            Tenant.Plans.Value = ["basic"];
            return (A("basic"), A("pro"));
        });
        var tenantB = await Task.Run(() =>
        {
            Tenant.Plans.Value = ["pro"];
            return (A("pro"), A("basic"));
        });
        var tenantAAgain = await Task.Run(() =>
        {
            Tenant.Plans.Value = ["basic"];
            return (A("basic"), A("pro"));
        });

        output.WriteLine($"A: {tenantA}; B: {tenantB}; A again: {tenantAAgain}");
        Assert.Equal(("pass", "fail"), tenantA);
        Assert.Equal(("pass", "fail"), tenantB);
        Assert.Equal(("pass", "fail"), tenantAAgain);
    }

    [Fact]
    public void M2_rule_strings_built_from_static_state_follow_it_on_every_run()
    {
        var previous = Limits.MaxTitle;
        try
        {
            Limits.MaxTitle = 5;
            Assert.Null(FormValidation.Run(new LimitedTitleForm("short"), ValidationMessages.Default));
            Assert.NotNull(FormValidation.Run(new LimitedTitleForm("longer title"), ValidationMessages.Default));
            Limits.MaxTitle = 50;
            Assert.Null(FormValidation.Run(new LimitedTitleForm("longer title"), ValidationMessages.Default));
            Limits.MaxTitle = 5;
            Assert.NotNull(FormValidation.Run(new LimitedTitleForm("longer title"), ValidationMessages.Default));
        }
        finally
        {
            Limits.MaxTitle = previous;
        }
    }

    // ------------------------------------------------------------------------------------------------ R1

    /// <summary>A form whose lazy rule reads state that its own PrepareForValidation sets.</summary>
    public sealed record PrepareSetsStateForm(string? Name) : IFormRequest
    {
        public bool NeedsName;
        public RuleSet Rules() => new() { ["name"] = [Rule.RequiredIf(() => NeedsName)] };
        public void PrepareForValidation(ValidationArray data) => NeedsName = true;
    }

    /// <summary>The same with an exclude rule: PrepareForValidation turns the exclusion on.</summary>
    public sealed record PrepareExcludesForm(string? Title) : IFormRequest
    {
        public bool Skip;
        public RuleSet Rules() => new() { ["title"] = [Rule.ExcludeIf(() => Skip), "required", "max:3"] };
        public void PrepareForValidation(ValidationArray data) => Skip = true;
    }

    [Fact]
    public void R1_lazy_rules_see_the_state_PrepareForValidation_sets()
    {
        // Laravel and base explode the rules after PrepareForValidation, so the closure reads the prepared state.
        for (var i = 0; i < 3; i++)
        {
            var required = FormValidation.Run(new PrepareSetsStateForm(null), ValidationMessages.Default);
            Assert.NotNull(required);
            Assert.Contains("name", required!.Keys);
            var dynamicForm = new PrepareSetsStateForm(null);
            var dynamic = FormValidation.RunRules(dynamicForm, dynamicForm.Rules(), ValidationMessages.Default, null);
            Assert.NotNull(dynamic);
            Assert.Equal(dynamic!.Keys.Order(), required.Keys.Order());

            Assert.Null(FormValidation.Run(new PrepareExcludesForm("too long"), ValidationMessages.Default));
        }
    }

    // ------------------------------------------------------------------------------------------------ M3

    [Fact]
    public async Task M3_a_singleton_provider_factory_gets_the_root_provider_not_a_request_scope()
    {
        var users = Users();
        IServiceProvider? factoryServices = null;
        IServiceProvider? requestServices = null;
        var built = 0;
        using var app = BuildApp(o => o.SingletonProvider("users", sp =>
            {
                Interlocked.Increment(ref built);
                factoryServices = sp;
                return users;
            }),
            routes: r => r.Get("/token", (sp, req) =>
            {
                requestServices = sp;
                return ValueTask.FromResult(Response.Text(req.GetUser<P1ReviewUser>()?.Id.ToString() ?? "none"));
            }, Requires.Auth("api")));

        var first = await Send(app, "/token", new Dictionary<string, string> { ["Authorization"] = "Bearer api-token-2" });
        var second = await Send(app, "/token", new Dictionary<string, string> { ["Authorization"] = "Bearer api-token-5" });

        Assert.Equal("2", first.TextBody);
        Assert.Equal("5", second.TextBody);
        Assert.Equal(1, built);
        Assert.NotNull(factoryServices);
        Assert.NotEqual(typeof(Request), factoryServices.GetType());
        Assert.NotSame(requestServices, factoryServices);
        // Both requests have ended and their scopes are disposed; the root provider still resolves.
        Assert.NotNull(factoryServices.GetService(typeof(IHasher)));
    }

    // ------------------------------------------------------------------------------------------------ n4

    [Fact]
    public void N4_hashing_a_long_token_leaves_no_plaintext_in_the_shared_byte_pool()
    {
        // Over 84 characters the UTF-8 bytes go through a rented ArrayPool buffer; the pool hands the same array back to
        // the next renter of that size on this thread.
        var token = "n4-token-" + new string('s', 300);
        var marker = System.Text.Encoding.UTF8.GetBytes(token)[..32];
        var size = System.Text.Encoding.UTF8.GetMaxByteCount(token.Length);

        _ = TokenGuard.Sha256(token);
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try
        {
            Assert.Equal(-1, rented.AsSpan().IndexOf(marker));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUp(int port)
    {
        using var client = new HttpClient();
        for (var i = 0; i < 400; i++)
        {
            try
            {
                (await client.GetAsync($"http://127.0.0.1:{port}/ping")).Dispose();
                return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException("The server did not start.");
    }
}
