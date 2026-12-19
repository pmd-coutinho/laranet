using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Support;
using LaraNet.Core.Web;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// The phase 2 test application: Breeze's <c>routes/auth.php</c> over <see cref="M17AccountProvider"/>, a password
/// broker (cache tokens, so no database), M18 mail to the array transport, and APP_URL set to the test host so the
/// links in the mail can be followed. Every event is recorded.
/// </summary>
internal sealed partial class AccountTestApp
{
    public AccountTestApp(int port = 0)
    {
        AppUrl = "http://127.0.0.1:" + port;
        Users = new M17AccountProvider(AuthTestApp.Hasher,
            new M17Account { Id = 1, Name = "Ada", Email = "ada@example.com", Password = AuthTestApp.Hasher.Make(AuthTestApp.Password), EmailVerifiedAt = DateTimeOffset.UtcNow },
            new M17Account { Id = 2, Name = "Grace", Email = "grace@example.com", Password = AuthTestApp.Hasher.Make(AuthTestApp.Password) });
    }

    public string AppUrl { get; }

    public M17AccountProvider Users { get; }

    public ManualTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    public ConcurrentQueue<object> Events { get; } = new();

    public IEnumerable<T> EventsOf<T>() => Events.OfType<T>();

    public static string LangDirectory => Path.Combine(RepositoryPath("samples", "Publishing", "Publishing.App"), "lang");

    public Application Build(Action<AuthOptions>? auth = null, Action<IServiceCollection>? services = null, Action<IRouter>? routes = null)
        => Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<TimeProvider>(Time);
                s.AddWeb();
                s.AddCache();
                s.AddEvents(e => e.ListenToAll(Events.Enqueue));
                s.AddHashing(o => o.BcryptRounds = 4);
                s.AddAppKey(AuthTestApp.AppKeyValue);
                s.AddTranslator(o => o.AddPath(LangDirectory));
                s.AddAuth(o =>
                {
                    o.Provider("users", _ => Users).SessionGuard("web");
                    o.TimeboxDuration = TimeSpan.Zero;
                    o.Passwords("users", configure: static b => b with { Driver = "cache" });
                    auth?.Invoke(o);
                });
                s.AddSignedUrls(AppUrl);
                s.AddMail(o =>
                {
                    o.AppName = "LaraNet";
                    o.AppUrl = AppUrl;
                    o.Default = "array";
                    o.AddArray("array");
                    o.From = new Address("hello@example.com", "LaraNet");
                });
                s.AddNotifications();
                services?.Invoke(s);
            })
            .WithRoutes(r => r.Map(routes ?? DefineRoutes)) // routes: an app without Breeze's (ForgotPasswordWithoutDefaultRoutesTest)
            .Build();

    /// <summary>The mail the array transport holds.</summary>
    public static IReadOnlyList<SentMessage> Mails(Application app) => ((ArrayTransport)app.Services.GetRequiredService<IMailManager>().Mailer().Transport).Messages;

    /// <summary>The button's link in a mail's text body.</summary>
    public static string LinkIn(SentMessage mail)
        => Link().Matches(mail.Original.TextBody!).Select(static m => m.Value.Replace("&amp;", "&", StringComparison.Ordinal))
            .First(static url => new Uri(url).AbsolutePath.Length > 1); // not the header's APP_URL

    [GeneratedRegex(@"https?://[^\s)\]]+")]
    private static partial Regex Link();

    private static void DefineRoutes(IRouter router)
    {
        router.Web().Group(web =>
        {
            var guest = Requires.Guest();
            var auth = Requires.Auth();
            web.Get("/login", static (_, request) => ValueTask.FromResult(Token(request))).Name("login");
            web.Post("/login", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                return await request.Auth().AttemptAsync(Credentials.Of(("email", form["email"].ToString()), ("password", form["password"].ToString())))
                    ? Redirect.Intended(request, "/dashboard")
                    : Response.Text("auth.failed", 422);
            });
            web.Post("/register", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var users = (M17AccountProvider)request.Auth().Guard().Provider!;
                var user = users.Create(form["name"].ToString(), form["email"].ToString(), form["password"].ToString());
                await request.Events().DispatchAsync(new Registered(user), request.Aborted);
                await request.Auth().LoginAsync(user);
                return Redirect.To("/dashboard");
            }, guest).Name("register");
            web.Get("/forgot-password", static (_, request) => ValueTask.FromResult(Token(request)), guest).Name("password.request");
            web.Post("/forgot-password", static async (_, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var status = await request.Passwords().SendResetLinkAsync(Credentials.Of(("email", form["email"].ToString())));
                return Response.Text(status + "|" + request.Trans(status)); // Breeze: back()->withErrors(['email' => __($status)])
            }, guest).Name("password.email");
            web.Get("/reset-password/{token}", static (_, request) =>
                ValueTask.FromResult(Response.Html("reset|" + request.RouteValues.GetString("token") + "|" + request.Query("email") + "|" + Hidden(request))), guest).Name("password.reset");
            web.Post("/reset-password", static async (services, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var users = (IUserProvider)request.Auth().Guard().Provider!;
                var hasher = services.GetRequiredService<IHasher>();
                var status = await request.Passwords().ResetAsync(
                    Credentials.Of(("email", form["email"].ToString()), ("password", form["password"].ToString()), ("token", form["token"].ToString())),
                    async (user, password) =>
                    {
                        users.SetAuthPassword(user, hasher.Make(password));
                        users.SetRememberToken(user, Str.Random(60));
                        await users.SaveAsync(user);
                        await request.Events().DispatchAsync(new PasswordReset(user), request.Aborted);
                    });
                return Response.Text(status + "|" + request.Trans(status));
            }, guest).Name("password.store");
            web.Get("/verify-email", static async (_, request) =>
                (await request.Auth().UserAsync() as IMustVerifyEmail)!.HasVerifiedEmail() ? Redirect.Intended(request, "/dashboard") : Response.Html("verify-notice|" + Hidden(request)), auth).Name("verification.notice");
            web.Get("/verify-email/{id}/{hash}", static async (_, request) =>
            {
                if (await EmailVerification.AuthorizeAsync(request, request.RouteValues.GetString("id"), request.RouteValues.GetString("hash")) is { } denied)
                    return denied;
                await EmailVerification.FulfillAsync(request);
                return Redirect.Intended(request, "/dashboard?verified=1");
            }, auth, Requires.Signed(), Throttle.With(6, 1)).Name("verification.verify");
            web.Post("/email/verification-notification", static async (services, request) =>
            {
                var user = (IMustVerifyEmail)(await request.Auth().UserAsync())!;
                if (user.HasVerifiedEmail())
                    return Redirect.To("/dashboard");
                await user.SendEmailVerificationNotificationAsync(services);
                return Response.Text("verification-link-sent");
            }, auth, Throttle.With(6, 1)).Name("verification.send");
            web.Get("/dashboard", static async (_, request) => Response.Text("dashboard:" + ((M17Account)(await request.Auth().UserAsync())!).Name), auth, Requires.Verified()).Name("dashboard");
            // M15's current_password rule on M17's guards (Breeze's password update and account deletion use it).
            web.Post("/current-password", static async (services, request) =>
            {
                var form = (await FormBinding.ReadAsync(request)).Form!;
                var data = LaraNet.Tests.ValidationM15Tests.Data("{\"current_password\":\"" + form["current_password"] + "\"}");
                var plain = LaraNet.Core.Validation.Validator.Make(data, new LaraNet.Core.Validation.RuleSet { ["current_password"] = "required|current_password" }, services: services);
                var web = LaraNet.Core.Validation.Validator.Make(data, new LaraNet.Core.Validation.RuleSet { ["current_password"] = "current_password:web" }, services: services);
                return Response.Text(plain.Passes() + ":" + web.Passes() + ":" + string.Join(",", plain.Errors.Get("current_password")));
            }, auth);
            web.Get("/billing", static (_, _) => ValueTask.FromResult(Response.Text("billing")), auth, EnsureEmailIsVerified.RedirectTo("billing.verify"));
            web.Get("/billing/verify", static (_, _) => ValueTask.FromResult(Response.Text("billing-verify"))).Name("billing.verify");
        });
    }

    private static Response Token(Request request) => Response.Html("<form>" + Hidden(request) + "</form>");

    private static string Hidden(Request request) => "<input type=\"hidden\" name=\"_token\" value=\"" + request.Session().Token + "\">";

    public static string RepositoryPath(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine([directory!.FullName, .. parts]);
    }
}
