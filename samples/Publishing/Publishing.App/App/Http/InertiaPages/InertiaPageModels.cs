using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Inertia;
using Publishing.App.App.Http.Views;
using Publishing.Data;

namespace Publishing.App.App.Http.InertiaPages;

// M11: the props of the Vue pages under /inertia. The LaraNet generator implements IInertiaPage for each class and
// writes their TypeScript types to resources/js/types/inertia.generated.d.ts, which the Vue pages import; renaming a
// property here makes `vue-tsc` fail on every page that still reads the old name.

/// <summary>
/// The props every page gets: the signed-in author (null for a guest), the request's locale, and (M14) the lines of
/// the <c>messages</c> group in that locale for <c>laravel-vue-i18n</c>, sent once per locale.
/// </summary>
[InertiaSharedProps]
public sealed partial class AppSharedProps
{
    public required SharedAuth Auth { get; init; }

    /// <summary>The request's locale (<c>en</c>, <c>pt</c>), as <c>SetLocale</c> chose it.</summary>
    public required string Locale { get; init; }

    [ShareTranslations("messages")]
    public required InertiaProp<InertiaTranslations> Translations { get; init; }
}

public sealed record SharedAuth(SharedUser? User);

public sealed record SharedUser(int Id, string Name, string Email);

/// <summary>The one-time flash data (<c>Inertia.Flash</c>): the status message after a form.</summary>
[InertiaFlashData]
public sealed class AppFlashData
{
    public string? Status { get; init; }
}

[InertiaPage("Home")]
public sealed partial class HomePage
{
    public required string Framework { get; init; }

    /// <summary>Whether the posts pages exist (the host has PostgreSQL).</summary>
    public required bool HasPosts { get; init; }
}

[InertiaPage("Auth/Login")]
public sealed partial class LoginPage
{
    /// <summary>The demo password, shown on the sign-in page like the Blade version's hint.</summary>
    public required string DemoPassword { get; init; }

    /// <summary>M17 phase 2: whether the account pages exist (the host has PostgreSQL): register, forgot password, remember me.</summary>
    public bool AccountPages { get; init; }
}

/// <summary>
/// The posts page. <c>Published</c> scrolls (each next page is merged by the client), <c>Drafts</c> is deferred to
/// a second request, <c>Authors</c> is sent once and remembered, and <c>Stats</c> is polled with a partial reload.
/// </summary>
[InertiaPage("Posts/Index")]
public sealed partial class PostsIndexPage
{
    public required InertiaProp<ScrollPage<PublishedPostRow>> Published { get; init; }

    /// <summary>The signed-in author's drafts; null for a guest. Loaded after the page renders.</summary>
    public required DeferProp<IReadOnlyList<DraftRow>?> Drafts { get; init; }

    public required InertiaProp<IReadOnlyList<AuthorRow>> Authors { get; init; }

    public required InertiaProp<PostStats> Stats { get; init; }
}

public sealed record AuthorRow(int Id, string Name);

public sealed record PostStats(int Published, int Drafts, DateTimeOffset CheckedAt);

[InertiaPage("Posts/Create")]
public sealed partial class PostsCreatePage
{
    /// <summary>The longest title the validation accepts, shown as a hint.</summary>
    public required int MaxTitleLength { get; init; }
}

/// <summary>The draft editor. Its history entries are encrypted (Inertia's <c>encryptHistory</c>).</summary>
[InertiaPage("Posts/Edit")]
public sealed partial class PostsEditPage
{
    /// <summary>M12: a live prop, reloaded when the author saves the draft elsewhere (<c>DraftSaved</c>).</summary>
    public required InertiaProp<EditableDraft> Post { get; init; }

    public required bool CanPublish { get; init; }
}

public sealed record EditableDraft(string Slug, string Title, string Body);

/// <summary>M12: the live page (see <c>InertiaLiveController</c>).</summary>
[InertiaPage("Posts/Live")]
public sealed partial class PostsLivePage
{
    /// <summary>The five newest published posts; replaced when a <c>PostPublished</c> broadcast arrives.</summary>
    public required InertiaProp<IReadOnlyList<PublishedPostRow>> Latest { get; init; }

    /// <summary>The signed-in author's drafts (null for a guest); reloaded on <c>DraftSaved</c>.</summary>
    public required DeferProp<IReadOnlyList<DraftRow>?> Drafts { get; init; }
}

[InertiaPage("Uploads/Create")]
public sealed partial class UploadsCreatePage
{
    public required long MaxUploadBytes { get; init; }
}

[InertiaPage("Uploads/Show")]
public sealed partial class UploadsShowPage
{
    public required UploadedFilePage File { get; init; }
}

// M17 phase 2: Breeze's Vue pages (resources/js/Pages/Auth, Profile, Dashboard).

[InertiaPage("Auth/Register")]
public sealed partial class RegisterPage;

[InertiaPage("Auth/ForgotPassword")]
public sealed partial class ForgotPasswordPage;

[InertiaPage("Auth/ResetPassword")]
public sealed partial class ResetPasswordPage
{
    public required string Token { get; init; }

    public required string Email { get; init; }
}

[InertiaPage("Auth/VerifyEmail")]
public sealed partial class VerifyEmailPage;

[InertiaPage("Auth/ConfirmPassword")]
public sealed partial class ConfirmPasswordPage;

[InertiaPage("Dashboard")]
public sealed partial class DashboardPage;

[InertiaPage("Profile/Edit")]
public sealed partial class ProfileEditPage
{
    public required string Name { get; init; }

    public required string Email { get; init; }

    /// <summary>Breeze's <c>mustVerifyEmail</c> with the user's <c>email_verified_at</c>: false shows the re-send link.</summary>
    public required bool Verified { get; init; }
}

[InertiaPage("Error")]
public sealed partial class ErrorPageProps
{
    public required int Status { get; init; }

    public required string Title { get; init; }

    public required string Message { get; init; }
}

/// <summary>Every type the Inertia pages serialize, for System.Text.Json source generation (trimming and AOT).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SharedAuth))]
[JsonSerializable(typeof(ScrollPage<PublishedPostRow>))]
[JsonSerializable(typeof(IReadOnlyList<DraftRow>))]
[JsonSerializable(typeof(IReadOnlyList<AuthorRow>))]
[JsonSerializable(typeof(IReadOnlyList<PublishedPostRow>))]
[JsonSerializable(typeof(PostStats))]
[JsonSerializable(typeof(EditableDraft))]
[JsonSerializable(typeof(UploadedFilePage))]
[JsonSerializable(typeof(long))]
public sealed partial class AppInertiaJsonContext : JsonSerializerContext;
