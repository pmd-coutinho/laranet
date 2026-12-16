using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Core.Infrastructure;
using Microsoft.AspNetCore.Mvc.Filters;
using Publishing.Data;
using RazorPages.Baseline;

// M10: the publishing app's browser pages on ASP.NET Core Razor Pages, the reference for the Blade benchmark
// (docs/evidence/m10-bench). Same data, SQL, layout and HTML as Publishing.App's views; the browser mechanisms are ASP.NET
// Core's own: cookie authentication, antiforgery, cookie TempData for flash, HTTP method override and status code pages.
var port = 8082;
var connectionString = Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING");
var maxPoolSize = PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPort))
        port = parsedPort;
    else if (args[i] == "--connection-string" && i + 1 < args.Length)
        connectionString = args[i + 1];
    else if (args[i] == "--db-max-pool-size" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPool))
        maxPoolSize = parsedPool;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// Every page declares its route (@page "/posts/{slug}/edit"), as Publishing.App's routes do.
builder.Services.AddRazorPages().AddMvcOptions(static options => options.Filters.Add(new PageExpiredFilter()));

// The session user: an encrypted authentication cookie (LaraNet keeps the user ID in its encrypted session cookie).
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(static options =>
    {
        options.Cookie.Name = "razor_auth";
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.LoginPath = "/login";
        options.ExpireTimeSpan = TimeSpan.FromMinutes(120);
        options.SlidingExpiration = true;
    });
builder.Services.AddAuthorization(static options =>
    options.AddPolicy(PostAbilities.EditDraft, static policy => policy.AddRequirements(DraftEditRequirement.Instance)));
builder.Services.AddSingleton<IAuthorizationHandler, DraftEditHandler>();

// The form field is LaraNet's _token, so the same browser script drives both hosts.
builder.Services.AddAntiforgery(static options =>
{
    options.FormFieldName = "_token";
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = "razor_csrf";
});
builder.Services.Configure<CookieTempDataProviderOptions>(static options => options.Cookie.Name = "razor_flash");

if (!string.IsNullOrWhiteSpace(connectionString))
    builder.Services.AddPublishingData(connectionString, maxPoolSize);
else
    builder.Services.AddInMemoryPublishingData();

var app = builder.Build();

app.UseStatusCodePagesWithReExecute("/error/{0}");
app.UseHttpMethodOverride(new HttpMethodOverrideOptions { FormFieldName = "_method" });
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", static () => Results.Text("OK", "text/plain; charset=utf-8"));
app.MapGet("/_diagnostics/gc", static () => Results.Text(MixedWorkload.GcSnapshot(), "application/json; charset=utf-8"));
app.MapGet("/_diagnostics/db", static (DbDiagnosticsTracker tracker) =>
    Results.Json(tracker.Snapshot(), PublishingJsonContext.Default.DbDiagnosticsSnapshot));
app.MapStaticAssets();
app.MapRazorPages();

Console.WriteLine($"Razor Pages baseline running on http://localhost:{port}");
await app.RunAsync();

namespace RazorPages.Baseline
{
    /// <summary>LaraNet answers a missing or wrong CSRF token with 419 Page Expired; Razor Pages with 400. Keep 419.</summary>
    public sealed class PageExpiredFilter : IAlwaysRunResultFilter
    {
        public void OnResultExecuting(ResultExecutingContext context)
        {
            if (context.Result is IAntiforgeryValidationFailedResult)
                context.Result = new StatusCodeResult(419);
        }

        public void OnResultExecuted(ResultExecutedContext context) { }
    }

    /// <summary>The same rule as Publishing.App's DraftEditPolicy: the owner, and only while the post is a draft.</summary>
    public sealed class DraftEditRequirement : IAuthorizationRequirement
    {
        public static readonly DraftEditRequirement Instance = new();
        public const string NotOwnerReason = "Only the post author can edit this draft.";
        public const string AlreadyPublishedReason = "Published posts cannot be edited.";
    }

    public sealed class DraftEditHandler : AuthorizationHandler<DraftEditRequirement, EditablePost>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, DraftEditRequirement requirement, EditablePost resource)
        {
            if (Authors.Id(context.User) != resource.AuthorId)
                context.Fail(new AuthorizationFailureReason(this, DraftEditRequirement.NotOwnerReason));
            else if (!string.Equals(resource.Status, PostStatus.Draft, StringComparison.Ordinal))
                context.Fail(new AuthorizationFailureReason(this, DraftEditRequirement.AlreadyPublishedReason));
            else
                context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }

    /// <summary>The seeded authors (Publishing.App's SessionAuthors) and the claims the cookie carries.</summary>
    public static class Authors
    {
        public const string DemoPassword = "password";

        public static int Id(ClaimsPrincipal user)
            => int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

        public static SeedAuthorDefinition? Attempt(string email, string password)
        {
            SeedAuthorDefinition? match = null;
            foreach (var author in PostDatabaseInitializer.CanonicalSeedAuthors)
            {
                if (string.Equals(author.Email, email.Trim(), StringComparison.OrdinalIgnoreCase))
                    match = author;
            }
            return string.Equals(password, DemoPassword, StringComparison.Ordinal) ? match : null;
        }

        public static ClaimsPrincipal Principal(SeedAuthorDefinition author)
            => new(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, author.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new Claim(ClaimTypes.Name, author.Name)
                ],
                CookieAuthenticationDefaults.AuthenticationScheme));
    }
}
