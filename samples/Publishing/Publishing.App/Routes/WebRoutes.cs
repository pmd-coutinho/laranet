using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Cache;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Localization;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Publishing.App.App.Http.InertiaPages;

namespace Publishing.App.Routes;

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

            // M17 phase 2: Breeze's routes/auth.php and profile routes, on the authors table.
            DefineAccountRoutes(web);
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
            DefineInertiaAccountRoutes(inertia);
            // M12: the live page (Inertia live props over the websocket server).
            inertia.Get("/inertia/live", GeneratedDispatchers.InertiaLiveController_Index).Name("inertia.live");
        });

        // M12: the websocket server (/app/{key} and Reverb's /apps HTTP API) outside the web group, and
        // /broadcasting/auth inside it (session user and CSRF), as Laravel's Broadcast::routes().
        router.MapBroadcastServer();
        router.MapBroadcastingAuth();
    }

    /// <summary>
    /// M17 phase 2: Breeze's <c>routes/auth.php</c> (guest: register, forgot and reset password; auth: email
    /// verification, password confirmation, password update) and its <c>/dashboard</c> and <c>/profile</c> routes. The
    /// verification link is signed and throttled (<c>signed</c>, <c>throttle:6,1</c>), as is the re-send. The profile
    /// page asks for the password again (<c>password.confirm</c>), so the confirm page has a route that uses it.
    /// </summary>
    private static void DefineAccountRoutes(ScopedRouter web)
    {
        var guest = Requires.Guest();
        var auth = Requires.Auth();
        web.Get("/register", GeneratedDispatchers.RegisteredUserController_Create, guest).Name("register");
        web.Post("/register", GeneratedDispatchers.RegisteredUserController_Store, guest).Name("register.store");
        web.Get("/forgot-password", GeneratedDispatchers.PasswordResetLinkController_Create, guest).Name("password.request");
        web.Post("/forgot-password", GeneratedDispatchers.PasswordResetLinkController_Store, guest).Name("password.email");
        web.Get("/reset-password/{token}", GeneratedDispatchers.NewPasswordController_Create, guest).Name("password.reset");
        web.Post("/reset-password", GeneratedDispatchers.NewPasswordController_Store, guest).Name("password.store");

        web.Get("/verify-email", GeneratedDispatchers.EmailVerificationController_Notice, auth).Name("verification.notice");
        web.Get("/verify-email/{id}/{hash}", GeneratedDispatchers.EmailVerificationController_Verify, auth, Requires.Signed(), Throttle.With(6, 1)).Name("verification.verify");
        web.Post("/email/verification-notification", GeneratedDispatchers.EmailVerificationController_Send, auth, Throttle.With(6, 1)).Name("verification.send");
        web.Get("/confirm-password", GeneratedDispatchers.ConfirmablePasswordController_Show, auth).Name("password.confirm");
        web.Post("/confirm-password", GeneratedDispatchers.ConfirmablePasswordController_Store, auth).Name("password.confirm.store");
        web.Put("/password", GeneratedDispatchers.ProfileController_UpdatePassword, auth).Name("password.update");

        web.Get("/dashboard", GeneratedDispatchers.ProfileController_Dashboard, auth, Requires.Verified()).Name("dashboard");
        web.Get("/profile", GeneratedDispatchers.ProfileController_Edit, auth, Requires.PasswordConfirm()).Name("profile.edit");
        web.Patch("/profile", GeneratedDispatchers.ProfileController_Update, auth).Name("profile.update");
        web.Delete("/profile", GeneratedDispatchers.ProfileController_Destroy, auth).Name("profile.destroy");
    }

    /// <summary>The same routes for the Vue pages, under <c>/inertia</c>; the verification link is the Blade group's.</summary>
    private static void DefineInertiaAccountRoutes(ScopedRouter inertia)
    {
        // A signed-in author on a guest page goes to the Vue dashboard (Laravel's RedirectIfAuthenticated::redirectUsing).
        var redirectIfAuthenticated = new RedirectIfAuthenticated { RedirectTo = static r => r.Services.GetRequiredService<UrlGenerator>().Route("inertia.dashboard") };
        Func<IServiceProvider, IMiddleware> guest = _ => redirectIfAuthenticated;
        var auth = Requires.Auth();
        inertia.Get("/inertia/register", GeneratedDispatchers.InertiaRegisteredUserController_Create, guest).Name("inertia.register");
        inertia.Post("/inertia/register", GeneratedDispatchers.InertiaRegisteredUserController_Store, guest).Name("inertia.register.store");
        inertia.Get("/inertia/forgot-password", GeneratedDispatchers.InertiaPasswordResetController_Create, guest).Name("inertia.password.request");
        inertia.Post("/inertia/forgot-password", GeneratedDispatchers.InertiaPasswordResetController_Store, guest).Name("inertia.password.email");
        inertia.Get("/inertia/reset-password/{token}", GeneratedDispatchers.InertiaPasswordResetController_Edit, guest).Name("inertia.password.reset");
        inertia.Post("/inertia/reset-password", GeneratedDispatchers.InertiaPasswordResetController_Update, guest).Name("inertia.password.store");

        inertia.Get("/inertia/verify-email", GeneratedDispatchers.InertiaEmailVerificationController_Notice, auth).Name("inertia.verification.notice");
        inertia.Post("/inertia/email/verification-notification", GeneratedDispatchers.InertiaEmailVerificationController_Send, auth, Throttle.With(6, 1)).Name("inertia.verification.send");
        inertia.Get("/inertia/confirm-password", GeneratedDispatchers.InertiaConfirmablePasswordController_Show, auth).Name("inertia.password.confirm");
        inertia.Post("/inertia/confirm-password", GeneratedDispatchers.InertiaConfirmablePasswordController_Store, auth).Name("inertia.password.confirm.store");
        inertia.Put("/inertia/password", GeneratedDispatchers.InertiaProfileController_UpdatePassword, auth).Name("inertia.password.update");

        inertia.Get("/inertia/dashboard", GeneratedDispatchers.InertiaProfileController_Dashboard, auth, Requires.Verified("inertia.verification.notice")).Name("inertia.dashboard");
        inertia.Get("/inertia/profile", GeneratedDispatchers.InertiaProfileController_Edit, auth, Requires.PasswordConfirm("inertia.password.confirm")).Name("inertia.profile.edit");
        inertia.Patch("/inertia/profile", GeneratedDispatchers.InertiaProfileController_Update, auth).Name("inertia.profile.update");
        inertia.Delete("/inertia/profile", GeneratedDispatchers.InertiaProfileController_Destroy, auth).Name("inertia.profile.destroy");
    }
}
