using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Web;
using LaraNetVue.App.Models;
using LaraNetVue.App.Support;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetVue.App.Http.InertiaPages;

public sealed record SharedUser(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("email_verified_at")] DateTimeOffset? EmailVerifiedAt,
    [property: JsonPropertyName("two_factor_enabled")] bool TwoFactorEnabled,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

public sealed record SharedAuth([property: JsonPropertyName("user")] SharedUser? User);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SharedAuth))]
[JsonSerializable(typeof(SharedUser))]
public sealed partial class AppInertiaJsonContext : JsonSerializerContext;

[InertiaSharedProps]
public sealed partial record AppSharedProps
{
    public string Name { get; init; } = "LaraNet";
    public SharedAuth Auth { get; init; } = new(null);
    public bool SidebarOpen { get; init; } = true;
}

/// <summary>
/// Mirrors Laravel 12 Vue starter kit's <c>HandleInertiaRequests</c> middleware: shares <c>name</c>,
/// <c>auth.user</c> (without secrets), and <c>sidebarOpen</c> on every Inertia response.
/// </summary>
public sealed class AppInertiaMiddleware : HandleInertiaRequests
{
    public override InertiaProps Share(Request request)
    {
        var user = request.GetUser<User>();
        var sidebarCookie = request.Cookie("sidebar_state");
        return base.Share(request).Merge(new AppSharedProps
        {
            Name = AppName(request),
            Auth = new SharedAuth(user is null
                ? null
                : new SharedUser(
                    user.Id,
                    user.Name,
                    user.Email,
                    user.EmailVerifiedAt,
                    user.TwoFactorConfirmedAt is not null,
                    user.CreatedAt,
                    user.UpdatedAt)),
            SidebarOpen = sidebarCookie is null || sidebarCookie == "true",
        });
    }

    private static string AppName(Request request) => KitConfig.Text(request.Services.GetService<LaraNet.Core.Configuration.ConfigRepository>(), "app.name", "LaraNet");

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request) => RenderRoot;

    private static Response RenderRoot(Request request, InertiaRootModel model)
        => Response.Html($$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title inertia>{{System.Net.WebUtility.HtmlEncode(AppName(request))}}</title>
              <script>
                (function () {
                  var saved = null;
                  try { saved = localStorage.getItem('appearance'); } catch (e) {}
                  var match = document.cookie.match(/(?:^|; )appearance=([^;]+)/);
                  var appearance = saved || (match ? decodeURIComponent(match[1]) : 'system');
                  var prefersDark = window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches;
                  if (appearance === 'dark' || (appearance === 'system' && prefersDark)) {
                    document.documentElement.classList.add('dark');
                  }
                })();
              </script>
              {{request.Services.GetService<Vite>()?.Tags("resources/css/app.css", "resources/js/app.ts") ?? ""}}
            </head>
            <body class="font-sans antialiased bg-background text-foreground">
              <script data-page="app" type="application/json">{{model.Page.ToScriptJson()}}</script>
              <div id="app"></div>
            </body>
            </html>
            """);

    protected override string? LoginRouteName => "login";
}
