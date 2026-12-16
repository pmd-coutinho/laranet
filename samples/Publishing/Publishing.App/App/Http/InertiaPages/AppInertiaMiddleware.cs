using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Web;
using Publishing.Data;

namespace Publishing.App.App.Http.InertiaPages;

/// <summary>
/// The publishing app's Inertia middleware (Laravel's <c>HandleInertiaRequests</c>): it shares the signed-in author
/// with every page with its locale and (M14) its lines, renders first visits in <c>Views/inertia/app.blade.html</c>, and sends guests to the Vue sign-in
/// page. The asset version is the base's: a hash of the Vite manifest.
/// </summary>
public sealed class AppInertiaMiddleware : HandleInertiaRequests
{
    private static readonly Func<Request, InertiaRootModel, Response> Root = static (request, model) => Publishing.App.Views_Inertia_App.Render(request, model);

    public override InertiaProps Share(Request request)
        => base.Share(request).Merge(new AppSharedProps
        {
            Auth = new SharedAuth(request.GetUser<AuthenticatedAuthor>() is { } author
                ? new SharedUser(author.Id, author.Name, author.Email)
                : null),
            Locale = request.CurrentLocale(),
            Translations = InertiaTranslations.Share(request, AppSharedProps.TranslationGroups),
        });

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request) => Root;

    protected override string? LoginRouteName => "inertia.login";
}
