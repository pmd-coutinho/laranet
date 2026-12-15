using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Localization;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using PoC.App.App.Http.InertiaPages;

namespace PoC.App.Routes;

/// <summary>
/// M9 browser routes. Everything here runs the web group (HTML errors, session, CSRF, session user); the JSON API in
/// <see cref="ApiRoutes"/> runs none of it. The draft pages need PostgreSQL, like the API's draft edit.
/// </summary>
public sealed class WebRoutes : IRouteDefinition
{
    public static void Define(IRouter router) => Define(router, withDatabase: false);

    private static IMiddleware Precognitive(IServiceProvider services) => services.GetRequiredService<HandlePrecognitiveRequests>();

    public static void Define(IRouter router, bool withDatabase)
    {
        // M14: SetLocale runs after the web group's session and user, so it can read both.
        router.Web().Middleware<SetLocale>().Group(web =>
        {
            web.Get("/", GeneratedDispatchers.HomeController_Index).Name("home");
            web.Get("/login", GeneratedDispatchers.SessionController_Create).Name("login");
            web.Post("/login", GeneratedDispatchers.SessionController_Store).Name("login.store");
            web.Post("/logout", GeneratedDispatchers.SessionController_Destroy).Name("logout");
            web.Get("/uploads", GeneratedDispatchers.HomeController_CreateUpload).Name("uploads.create");
            web.Post("/uploads", GeneratedDispatchers.HomeController_StoreUpload).Name("uploads.store");
            web.Post("/locale", GeneratedDispatchers.LocaleController_Update).Name("locale.update");

            if (!withDatabase)
                return;
            web.Get("/posts", GeneratedDispatchers.DraftPageController_Index).Name("posts.index");
            web.Get("/posts/create", GeneratedDispatchers.DraftPageController_Create).Name("posts.create");
            web.Post("/posts", GeneratedDispatchers.DraftPageController_Store).Name("posts.store");
            web.Get("/posts/{post}/edit", GeneratedDispatchers.DraftPageController_Edit).Name("posts.edit");
            web.Put("/posts/{post}", GeneratedDispatchers.DraftPageController_Update).Name("posts.update");
            web.Post("/posts/{post}/publish", GeneratedDispatchers.DraftPageController_Publish).Name("posts.publish");
        });

        // M11: the same UI as Vue 3 pages through Inertia, under /inertia, beside the Blade pages. SetLocale (M14) runs
        // first, as a Laravel app puts its locale middleware before HandleInertiaRequests: the actions' validation
        // messages and the shared props are built in the request's locale.
        router.Web().Middleware<SetLocale>().Middleware<AppInertiaMiddleware>().Group(inertia =>
        {
            inertia.Get("/inertia", GeneratedDispatchers.InertiaHomeController_Index).Name("inertia.home");
            inertia.Post("/inertia/locale", GeneratedDispatchers.InertiaLocaleController_Update).Name("inertia.locale.update");
            inertia.Get("/inertia/translations/{locale}", GeneratedDispatchers.InertiaLocaleController_Lines).Name("inertia.translations");
            inertia.Get("/inertia/login", GeneratedDispatchers.InertiaSessionController_Create).Name("inertia.login");
            inertia.Post("/inertia/login", GeneratedDispatchers.InertiaSessionController_Store).Name("inertia.login.store");
            inertia.Post("/inertia/logout", GeneratedDispatchers.InertiaSessionController_Destroy).Name("inertia.logout");
            inertia.Get("/inertia/uploads", GeneratedDispatchers.InertiaHomeController_CreateUpload).Name("inertia.uploads.create");
            inertia.Post("/inertia/uploads", GeneratedDispatchers.InertiaHomeController_StoreUpload).Name("inertia.uploads.store");

            if (!withDatabase)
                return;
            inertia.Get("/inertia/posts", GeneratedDispatchers.InertiaPostController_Index).Name("inertia.posts.index");
            inertia.Get("/inertia/posts/create", GeneratedDispatchers.InertiaPostController_Create).Name("inertia.posts.create");
            // Live validation of the create form (Laravel's HandlePrecognitiveRequests on the route).
            inertia.Post("/inertia/posts", GeneratedDispatchers.InertiaPostController_Store, Precognitive).Name("inertia.posts.store");
            inertia.Get("/inertia/posts/{post}/edit", GeneratedDispatchers.InertiaPostController_Edit).Name("inertia.posts.edit");
            inertia.Put("/inertia/posts/{post}", GeneratedDispatchers.InertiaPostController_Update).Name("inertia.posts.update");
            inertia.Post("/inertia/posts/{post}/publish", GeneratedDispatchers.InertiaPostController_Publish).Name("inertia.posts.publish");
            // M12: the live page (Inertia live props over the websocket server).
            inertia.Get("/inertia/live", GeneratedDispatchers.InertiaLiveController_Index).Name("inertia.live");
        });

        // M12: the websocket server (/app/{key} and Reverb's /apps HTTP API) outside the web group, and
        // /broadcasting/auth inside it (session user and CSRF), as Laravel's Broadcast::routes().
        router.MapBroadcastServer();
        router.MapBroadcastingAuth();
    }
}
