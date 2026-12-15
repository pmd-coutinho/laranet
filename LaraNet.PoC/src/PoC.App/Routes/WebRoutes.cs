using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;

namespace PoC.App.Routes;

/// <summary>
/// M9 browser routes. Everything here runs the web group (HTML errors, session, CSRF, session user); the JSON API in
/// <see cref="ApiRoutes"/> runs none of it. The draft pages need PostgreSQL, like the API's draft edit.
/// </summary>
public sealed class WebRoutes : IRouteDefinition
{
    public static void Define(IRouter router) => Define(router, withDatabase: false);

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
    }
}
