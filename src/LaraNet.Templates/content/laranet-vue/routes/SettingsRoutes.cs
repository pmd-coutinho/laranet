using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNetVue.App.Http.Controllers.Settings;
using LaraNetVue.App.Http.InertiaPages;
using LaraNetVue.App.Http.Requests;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetVue.Routes;

/// <summary>Mirrors Laravel 12's <c>routes/settings.php</c>.</summary>
public static class SettingsRoutes
{
    public static void Map(IRouter router)
    {
        var profile = new ProfileController();
        var security = new SecurityController();
        var appearance = new AppearanceController();

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Group(auth =>
        {
            auth.Get("/settings", (_, req) => ValueTask.FromResult(Redirect.To(req, "/settings/profile")));
            auth.Get("/settings/profile", (_, req) => profile.Edit(req)).Name("profile.edit");
            auth.Patch("/settings/profile", async (sp, req) =>
            {
                var form = await RequestInputReader.ReadAsync<ProfileUpdateRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors);
                return await profile.Update(form, req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<UrlGenerator>(), req.Aborted).ConfigureAwait(false);
            }).Name("profile.update");
        });

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Middleware(Requires.Verified()).Group(verified =>
        {
            verified.Delete("/settings/profile", async (sp, req) =>
            {
                var form = await RequestInputReader.ReadAsync<ProfileDeleteRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors);
                return await profile.Destroy(form, req, sp.GetRequiredService<AppDbContext>(), req.Aborted).ConfigureAwait(false);
            }).Name("profile.destroy");

            verified.Middleware(Throttle.With(6, 1, "user-password.update:")).Group(throttled =>
            {
                throttled.Put("/settings/password", async (sp, req) =>
                {
                    var form = await RequestInputReader.ReadAsync<PasswordUpdateRequest>(req, req.Aborted).ConfigureAwait(false);
                    if (form is null) return Response.Error("Invalid request.", 400);
                    if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                        return Redirect.Back(req).WithErrors(req, errors);
                    return await security.Update(form, req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IHasher>(), req.Aborted).ConfigureAwait(false);
                }).Name("user-password.update");
            });

            verified.Get("/settings/appearance", (_, req) => appearance.Edit(req)).Name("appearance.edit");
        });

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Middleware(Requires.Verified())
            .Middleware(_ => new RequirePasswordWhenTwoFactorConfirmPassword()).Group(confirmed =>
        {
            confirmed.Get("/settings/security", (sp, req) =>
                security.Edit(req, sp.GetRequiredService<TwoFactorOptions>())).Name("security.edit");
        });
    }

    private sealed class RequirePasswordWhenTwoFactorConfirmPassword : IMiddleware
    {
        private static readonly RequirePassword Inner = new();

        public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            var options = request.Services.GetService<TwoFactorOptions>();
            if (options is { Enabled: true, ConfirmPassword: true })
                return Inner.HandleAsync(request, next);
            return next(request);
        }
    }
}
