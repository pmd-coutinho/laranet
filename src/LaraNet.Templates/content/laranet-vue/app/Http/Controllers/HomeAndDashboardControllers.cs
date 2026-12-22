using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNetVue.App.Http.InertiaPages;

namespace LaraNetVue.App.Http.Controllers;

public static class HomeController
{
    public static ValueTask<Response> Index(IServiceProvider _, Request request)
        => Inertia.Render(request, new WelcomePage
        {
#if (noRegister)
            CanRegister = false,
#else
            CanRegister = true,
#endif
        });
}

public static class DashboardController
{
    public static ValueTask<Response> Index(IServiceProvider _, Request request)
        => Inertia.Render(request, new DashboardPage());
}

public static class HealthController
{
    public static ValueTask<Response> Up(IServiceProvider _, Request __)
        => ValueTask.FromResult(Response.Text("ok"));
}
