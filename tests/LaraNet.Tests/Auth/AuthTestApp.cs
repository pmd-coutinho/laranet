using System.Collections.Concurrent;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Tests.Auth;

/// <summary>A user model as an application writes it: the generator implements Laravel's Authenticatable contract.</summary>
[Authenticatable, HasApiTokens]
public sealed partial class M17User
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? RememberToken { get; set; }
    public string? ApiToken { get; set; }

    public M17User Copy() => new() { Id = Id, Name = Name, Email = Email, Password = Password, RememberToken = RememberToken, ApiToken = ApiToken };
}

/// <summary>
/// The M17 test application: Laravel's default <c>config/auth.php</c> (a <c>web</c> session guard over a
/// <c>users</c> provider), a token guard (<c>api</c>, hashed <c>api_token</c>), Sanctum, signed URLs and login
/// throttling, with the routes a Breeze-style app has. Every event is recorded.
/// </summary>
internal sealed class AuthTestApp
{
    public const string AppKeyValue = "base64:4m4rGq0e3C1kM8hxv2a1+v6hL0k9sYdQ3c7lB5n8p2w=";
    public const string Password = "secret-password";

    // Cost 4 keeps the tests fast; the cost defaults are tested in HashingM17Tests.
    public static readonly HashManager Hasher = new(new HashingOptions { BcryptRounds = 4 });

    public AuthTestApp()
    {
        Users = new InMemoryUserProvider<M17User>(Hasher,
        [
            new M17User { Id = 1, Name = "Ada", Email = "ada@example.com", Password = Hasher.Make(Password), ApiToken = TokenGuard.Sha256("ada-api-token") },
            new M17User { Id = 2, Name = "Grace", Email = "grace@example.com", Password = Hasher.Make(Password) },
        ], static u => u.Copy(), static (u, key) => key switch
        {
            "email" => u.Email,
            "name" => u.Name,
            "api_token" => u.ApiToken,
            _ => throw new ArgumentException(key),
        });
    }

    public InMemoryUserProvider<M17User> Users { get; }

    public ManualTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    public ConcurrentQueue<object> Events { get; } = new();

    public ConcurrentQueue<string> LockoutPaths { get; } = new();

    public IEnumerable<T> EventsOf<T>() => Events.OfType<T>();

    public Application Build(Action<AuthOptions>? auth = null, Action<IServiceCollection>? services = null, Action<IRouter>? routes = null)
        => Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<TimeProvider>(Time);
                s.AddWeb();
                s.AddCache();
                // The request is pooled: a listener reads it during the dispatch, not later.
                s.AddEvents(e => e.ListenToAll(Events.Enqueue).Listen<LaraNet.Core.Auth.Events.Lockout>(l => LockoutPaths.Enqueue(l.Request.Path)));
                s.AddHashing(o => o.BcryptRounds = 4);
                s.AddAppKey(AppKeyValue);
                s.AddAuth(o =>
                {
                    o.Provider("users", _ => Users)
                     .SessionGuard("web")
                     .TokenGuard("api", hash: true)
                     .SanctumGuard();
                    auth?.Invoke(o);
                });
                s.AddSanctum(o => o.Stateful.Add("spa.example.test"));
                s.AddSignedUrls();
                services?.Invoke(s);
            })
            .WithRoutes(r => r.Map(router =>
            {
                DefineRoutes(router);
                routes?.Invoke(router);
            }))
            .Build();

    private static void DefineRoutes(IRouter router)
    {
        router.Web().Group(web =>
        {
            web.Get("/", static (_, _) => ValueTask.FromResult(Response.Text("home")));
            web.Get("/login", static (_, request) => ValueTask.FromResult(Response.Html(
                "<form><input type=\"hidden\" name=\"_token\" value=\"" + request.Session().Token + "\"></form>"))).Name("login");
            web.Post("/login", static async (services, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var email = form["email"].ToString();
                var throttle = services.GetRequiredService<LoginRateLimiter>();
                if (await throttle.EnsureIsNotRateLimitedAsync(request, email) is { } errors)
                    return Response.Text("throttled:" + errors["email"][0]);
                var credentials = Credentials.Of(("email", email), ("password", form["password"].ToString()));
                if (!await request.Auth().AttemptAsync(credentials, remember: form["remember"] == "1"))
                {
                    await throttle.HitAsync(request, email);
                    return Response.Text("auth.failed", 422);
                }
                await throttle.ClearAsync(request, email);
                return Redirect.Intended(request, "/dashboard");
            });
            web.Post("/logout", static async (_, request) =>
            {
                await request.Auth().LogoutAsync();
                request.Session().Invalidate();
                return Redirect.To("/");
            });
            web.Get("/dashboard", static async (_, request) =>
                Response.Text("dashboard:" + (await request.Auth().UserAsync<M17User>())!.Name + ":" + request.Auth().ViaRemember), Requires.Auth()).Name("dashboard");
            web.Get("/current", static (_, request) =>
                ValueTask.FromResult(Response.Text("current:" + (request.GetUser<M17User>()?.Name ?? "nobody"))));
            web.Get("/guest", static (_, _) => ValueTask.FromResult(Response.Text("guest")), Requires.Guest());
            web.Get("/settings", static (_, _) => ValueTask.FromResult(Response.Text("settings")), Requires.Auth(), Requires.PasswordConfirm());
            web.Get("/confirm-password", static (_, _) => ValueTask.FromResult(Response.Text("confirm"))).Name("password.confirm");
            web.Post("/confirm-password", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var user = (await request.Auth().UserAsync<M17User>())!;
                if (!await request.Auth().Guard("web").ValidateAsync(Credentials.Of(("email", user.Email), ("password", form["password"].ToString()))))
                    return Response.Text("wrong", 422);
                request.PasswordConfirmed();
                return Redirect.Intended(request, "/dashboard");
            }, Requires.Auth());
            web.Post("/logout-other-devices", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                await request.Auth().LogoutOtherDevicesAsync(form["password"].ToString());
                return Response.Text("others-out");
            }, Requires.Auth());
            web.Get("/protected", static (_, _) => ValueTask.FromResult(Response.Text("protected")), Requires.Auth(), Requires.Session());
            web.Get("/unsubscribe/{user}", static (_, request) => ValueTask.FromResult(Response.Text("unsubscribed:" + request.RouteValues.GetString("user"))),
                Requires.Signed()).Name("unsubscribe");
            web.Get("/relative/{user}", static (_, request) => ValueTask.FromResult(Response.Text("relative:" + request.RouteValues.GetString("user"))),
                Requires.Signed(relative: true)).Name("relative");
            web.Get("/tracked", static (_, _) => ValueTask.FromResult(Response.Text("tracked")), Requires.Signed(false, "utm_source")).Name("tracked");
        });

        // API routes: stateless; Sanctum's stateful middleware adds the session for the first-party SPA.
        router.Prefix("api").Middleware(static sp => sp.GetRequiredService<EnsureFrontendRequestsAreStateful>()).Group(api =>
        {
            api.Get("/user", static async (_, request) =>
            {
                var user = (await request.Auth().Guard("sanctum").UserAsync() as M17User)!;
                var token = request.CurrentAccessToken();
                return Response.Text($"user:{user.Name}:{(token is TransientToken ? "transient" : token is PersonalAccessToken p ? p.Name : "none")}:{user.TokenCan("posts:read")}");
            }, Requires.Auth("sanctum"));
            api.Get("/posts", static (_, _) => ValueTask.FromResult(Response.Text("posts")), Requires.Auth("sanctum"), Requires.Abilities("posts:read", "posts:list"));
            api.Get("/any", static (_, _) => ValueTask.FromResult(Response.Text("any")), Requires.Auth("sanctum"), Requires.Ability("posts:read", "posts:write"));
            api.Post("/spa-write", static (_, request) => ValueTask.FromResult(Response.Text("wrote:" + request.GetUser<M17User>()!.Name)), Requires.Auth("sanctum"));
            api.Get("/token-guard", static async (_, request) =>
                Response.Text("api:" + ((await request.Auth().Guard("api").UserAsync()) as M17User)!.Name), Requires.Auth("api"));
            api.Get("/either", static (_, request) => ValueTask.FromResult(Response.Text("either:" + request.GetUser<M17User>()!.Name)), Requires.Auth("api", "sanctum"));
        });
    }
}
