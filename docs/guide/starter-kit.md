# LaraNet Vue Starter Kit

The `laranet-vue` template mirrors Laravel 12's Vue starter kit (`laravel/vue-starter-kit@b634812983c8757cfc75a3b22b60abc7fa69896d`) adapted for Inertia v3 and Vite 8, with all CDN font/script links removed for offline and strict-CSP security.

## Directory layout

| Path | Purpose |
|---|---|
| `Program.cs` | Entry point: loads `.env`, registers providers, maps routes, runs Kestrel or Artisan CLI |
| `app/Models/User.cs` | `[Authenticatable]` user implementing `IMustVerifyEmail`, `ICanResetPassword`, `ITwoFactorAuthenticatable`, `INotifiable` |
| `app/Providers/AppServiceProvider.cs` | Configures EF Core, cache, queue, mail, sessions, auth, 2FA, signed URLs, Vite, and Inertia |
| `app/Http/Controllers/` | Home, Dashboard, Auth (login, register, password reset, verification, confirm password, 2FA), Settings (profile, security, appearance) |
| `app/Http/Requests/` | Form requests (`LoginRequest`, `RegisterRequest`, `ProfileUpdateRequest`, etc.) and AOT-safe `RequestInputReader` |
| `app/Http/InertiaPages/PageModels.cs` | Typed `[InertiaPage]` records generating TypeScript props |
| `config/*.json` | `app`, `auth`, `cache`, `database`, `fortify`, `mail`, `queue`, `session`: reference copies of the matching Laravel config files, showing the settings the app uses. LaraNet does not load them: the settings that take effect are in `app/Providers/AppServiceProvider.cs`, `.env` and [`IConfigFile` classes](configuration.md). For example, registration and two-factor are on or off because their routes exist or not (`--noRegister`, `--noTwoFactor`), not because of `fortify.json`. |
| `database/` | `AppDbContext`, `DesignTimeDbContextFactory`, `Migrations/20260101000000_InitialCreate.cs`, `Factories/UserFactory.cs`, `Seeders/DatabaseSeeder.cs` |
| `routes/` | `WebRoutes.cs`, `AuthRoutes.cs`, `SettingsRoutes.cs` |
| `resources/js/` | Inertia v3 + Vue 3 app: 12 pages, 8 layouts, 4 composables, 23 components, 21 UI primitive folders, typed `routes/` helpers |
| `resources/views/inertia/app.blade.html` | Root HTML view (no CDN links; FOUC-free dark mode script) |
| `tests/MyApp.Tests/` | Feature tests using M19 helpers and `SqliteRefreshDatabase` |

## Security defaults

- **No secrets shipped:** `.env` is git-ignored; `.env.example` ships with an empty `APP_KEY=`. `dotnet run -- key:generate` populates a 32-byte key.
- **Production fail-fast:** Starting with `APP_ENV=production` and an empty `APP_KEY` throws immediately at startup.
- **CSRF & sessions:** Every state-changing web route runs `VerifyCsrfToken`. Login, 2FA login, and logout regenerate/invalidate the session and CSRF token.
- **Two-factor authentication:** TOTP (RFC 6238, HMAC-SHA1, 160-bit secret), pure-C# inline SVG QR codes, cache-backed replay protection, encrypted secrets and recovery codes at rest (AES-256-CBC + HMAC-SHA256), single-use constant-time recovery codes.
- **Zero CDN:** All fonts use a local/system font stack; `package-lock.json` pins every npm dependency.
- **User enumeration:** Follows `docs/parity/auth.md` — `forgot-password` uses a 500 ms timebox and returns Laravel's `passwords.user` / `passwords.sent` messages. Apps requiring stricter non-enumeration can map `passwords.user` and `passwords.throttled` to `passwords.sent` in `PasswordResetLinkController.Store`.

## Adding a feature

### 1. Model and migration

Add your entity in `app/Models/` and map it in `database/AppDbContext.cs`. Create an EF Core migration with `dotnet ef` (install once with `dotnet tool install --global dotnet-ef`), or add a migration class under `database/Migrations/` modeled on `20260101000000_InitialCreate.cs`:

```bash
dotnet ef migrations add CreateAnnouncementsTable -o database/Migrations
dotnet run -- migrate
```

### 2. Inertia pages and JSON serialization

Define a `[InertiaPage("...")]` `partial record` in `app/Http/InertiaPages/`:

```csharp
[InertiaPage("announcements/Index")]
public sealed partial record AnnouncementsIndexPage
{
    public IReadOnlyList<AnnouncementItem> Announcements { get; init; } = [];
}

public sealed record AnnouncementItem(long Id, string Title, string Body, string AuthorName, bool CanDelete);
```

Because LaraNet serializes Inertia props without reflection using `AppInertiaJsonContext` (in `app/Http/InertiaPages/AppInertiaMiddleware.cs`), register any custom DTO or collection types used as page props on `AppInertiaJsonContext`:

```csharp
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SharedAuth))]
[JsonSerializable(typeof(SharedUser))]
[JsonSerializable(typeof(IReadOnlyList<AnnouncementItem>))]
[JsonSerializable(typeof(AnnouncementItem))]
public sealed partial class AppInertiaJsonContext : JsonSerializerContext;
```

### 3. Form requests

Implement `IFormRequest` (`LaraNet.Core.Http`) in `app/Http/Requests/` and register `[JsonSerializable(typeof(StoreAnnouncementRequest))]` on `StarterKitRequestsJsonContext` in `app/Http/Requests/RequestInputReader.cs` so `RequestInputReader.ReadAsync<StoreAnnouncementRequest>(request, ct)` can deserialize Inertia JSON bodies:

```csharp
using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;

public sealed record StoreAnnouncementRequest(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("body")] string Body) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|max:120",
        ["body"] = "required|string|min:10",
    };
}
```

In the controller, read and validate the request with `LocalizedValidation.Run`:

```csharp
var input = await RequestInputReader.ReadAsync<StoreAnnouncementRequest>(request, ct)
    ?? new StoreAnnouncementRequest("", "");
if (LocalizedValidation.Run(input, request) is { Count: > 0 } errors)
    return Redirect.Back(request).WithErrors(request, errors);
```

### 4. Policies and authorization

`AppServiceProvider` and `StarterKitTestApp` already register `services.AddAuthorizer()`, `services.AddGate<User>()`, and call `AppServiceProvider.RegisterAppServices(services)`. Implement `IResourcePolicy<User, TResource>` in `app/Policies/`:

```csharp
public sealed class AnnouncementPolicy : IResourcePolicy<User, Announcement>
{
    public PolicyResult Authorize(User user, Announcement announcement, string ability) => ability switch
    {
        "delete" => announcement.UserId == user.Id
            ? PolicyResult.Allow()
            : PolicyResult.Deny("Only the author can delete this announcement."),
        _ => PolicyResult.Deny(),
    };
}
```

Register your policy and controller inside `AppServiceProvider.RegisterAppServices(IServiceCollection services)` so both the web app and `tests/*/TestCase.cs` share them automatically:

```csharp
public static void RegisterAppServices(IServiceCollection services)
{
    services.AddPolicy<User, Announcement, AnnouncementPolicy>();
    services.AddScoped<AnnouncementController>();
}
```

Check the policy in a controller:

```csharp
if (!request.Gate().Allows("delete", announcement))
    return Response.Text("Forbidden", statusCode: 403);
// Or throw AuthorizationException (rendered as 403 by the exception handler):
request.Gate().Authorize("delete", announcement);
```

### 5. Queued mailables

Subclass `Mailable` and implement `IShouldQueue` (`LaraNet.Core.Queue`). Public properties on the mailable are serialized by the source generator when queued:

```csharp
public sealed partial class AnnouncementPublishedMail : Mailable, IShouldQueue
{
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";

    public override Envelope Envelope() => new() { Subject = $"New announcement: {Title}" };
    public override Content Content() => new() { HtmlString = $"<h1>{Title}</h1><p>{Body}</p>" };
}
```

Inject `IMailer` into your controller and queue it (since `User` implements `IMailRecipient`):

```csharp
await mailer.To(user).QueueAsync(new AnnouncementPublishedMail { Title = announcement.Title, Body = announcement.Body }, ct);
```

### 6. Faking mail and queues in feature tests

Use `LaraNet.Testing.Fakes.Mail.Fake(env.App)` or `LaraNet.Testing.Fakes.Queue.Fake(env.App)`:

```csharp
using Mail = LaraNet.Testing.Fakes.Mail;
using Queue = LaraNet.Testing.Fakes.Queue;

var mail = Mail.Fake(env.App);
// ... perform POST /announcements ...
mail.AssertQueued<AnnouncementPublishedMail>(m => m.Title == "Launch day");
```

With `Queue.Fake(env.App)`, queued mailables are pushed as `SendQueuedMailable`:

```csharp
var queue = Queue.Fake(env.App);
// ... perform POST /announcements ...
queue.AssertPushed<SendQueuedMailable>();
```
