using LaraNet.Core.Auth;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNetVue.App.Http.Controllers;
using LaraNetVue.App.Http.InertiaPages;

namespace LaraNetVue.Routes;

/// <summary>Mirrors Laravel 12's <c>routes/web.php</c>.</summary>
public static class WebRoutes
{
    public static void Map(IRouter router)
    {
        router.Get("/up", HealthController.Up);

        router.Web().Middleware<AppInertiaMiddleware>().Group(web =>
        {
            web.Get("/", HomeController.Index).Name("home");
        });

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Middleware(Requires.Verified()).Group(auth =>
        {
            auth.Get("/dashboard", DashboardController.Index).Name("dashboard");
        });
    }
}
