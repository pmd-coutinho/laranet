using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNetVue.App.Http.Controllers.Auth;
using LaraNetVue.App.Http.InertiaPages;
using LaraNetVue.App.Http.Requests;
using LaraNetVue.App.Support;
using LaraNetVue.Database;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetVue.Routes;

/// <summary>Mirrors Laravel Fortify's authentication and two-factor routes for the Vue starter kit.</summary>
public static class AuthRoutes
{
    public static void Map(IRouter router)
    {
        var login = new AuthenticatedSessionController();
#if (!noRegister)
        var register = new RegisteredUserController();
#endif
        var forgot = new PasswordResetLinkController();
        var reset = new NewPasswordController();
        var verifyPrompt = new EmailVerificationPromptController();
        var verifyEmail = new VerifyEmailController();
        var verifyNotify = new EmailVerificationNotificationController();
        var confirmPassword = new ConfirmablePasswordController();
        var confirmStatus = new ConfirmedPasswordStatusController();
#if (!noTwoFactor)
        var twoFactorChallenge = new TwoFactorAuthenticatedSessionController();
        var twoFactor = new TwoFactorAuthenticationController();
        var confirmTwoFactor = new ConfirmedTwoFactorAuthenticationController();
        var qrCode = new TwoFactorQrCodeController();
        var secretKey = new TwoFactorSecretKeyController();
        var recoveryCodes = new RecoveryCodeController();
#endif

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Guest()).Group(guest =>
        {
            guest.Get("/login", (_, req) => login.Create(req)).Name("login");
            guest.Post("/login", async (sp, req) =>
            {
                var form = await RequestInputReader.ReadAsync<LoginRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors);
                return await login.Store(
                    form, req,
                    sp.GetRequiredService<AppDbContext>(),
                    sp.GetRequiredService<IHasher>(),
                    sp.GetRequiredService<LoginRateLimiter>(),
                    sp.GetRequiredService<TwoFactorOptions>(),
                    sp.GetRequiredService<UrlGenerator>(),
                    req.Aborted).ConfigureAwait(false);
            }).Name("login.store");


            guest.Get("/forgot-password", (_, req) => forgot.Create(req)).Name("password.request");
            guest.Post("/forgot-password", async (_, req) =>
            {
                var form = await RequestInputReader.ReadAsync<ForgotPasswordRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors);
                return await forgot.Store(form, req, req.Aborted).ConfigureAwait(false);
            }).Name("password.email");

            guest.Get("/reset-password/{token}", (_, req) =>
                reset.Create(req.RouteParam("token") ?? "", new ResetPasswordQuery(req.Query("email")), req)).Name("password.reset");
            guest.Post("/reset-password", async (sp, req) =>
            {
                var form = await RequestInputReader.ReadAsync<ResetPasswordRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors);
                return await reset.Store(
                    form, req,
                    sp.GetRequiredService<AppDbContext>(),
                    sp.GetRequiredService<IHasher>(),
                    sp.GetRequiredService<IEventDispatcher>(),
                    sp.GetRequiredService<UrlGenerator>(),
                    req.Aborted).ConfigureAwait(false);
            }).Name("password.update");

        });

#if (!noRegister)
        // Fortify's Features::registration(): config/fortify.json "registration". The gate runs before the guest check, so
        // the routes answer 404 to everyone (a signed-in user too) while registration is off, as if they did not exist.
        router.Web().Middleware(_ => FeatureGate.Registration).Middleware<AppInertiaMiddleware>().Middleware(Requires.Guest()).Group(open =>
        {
        open.Get("/register", (_, req) => register.Create(req)).Name("register");
        open.Post("/register", async (sp, req) =>
        {
            var form = await RequestInputReader.ReadAsync<RegisterRequest>(req, req.Aborted).ConfigureAwait(false);
            if (form is null) return Response.Error("Invalid request.", 400);
            if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                return Redirect.Back(req).WithErrors(req, errors);
            return await register.Store(
                form, req,
                sp.GetRequiredService<AppDbContext>(),
                sp.GetRequiredService<IHasher>(),
                sp.GetRequiredService<IEventDispatcher>(),
                sp.GetRequiredService<UrlGenerator>(),
                req.Aborted).ConfigureAwait(false);
        }).Name("register.store");
        });
#endif

#if (!noTwoFactor)
        // Features::twoFactorAuthentication(): off in config/fortify.json closes every two-factor route with a 404.
        router.Web().Middleware(_ => FeatureGate.TwoFactor).Middleware<AppInertiaMiddleware>().Middleware(Requires.Guest()).Group(open =>
        {
        open.Get("/two-factor-challenge", async (sp, req) =>
            await twoFactorChallenge.Create(req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<UrlGenerator>(), req.Aborted).ConfigureAwait(false))
            .Name("two-factor.login");
        open.Post("/two-factor-challenge", async (sp, req) =>
        {
            var form = await RequestInputReader.ReadAsync<TwoFactorLoginRequest>(req, req.Aborted).ConfigureAwait(false) ?? new TwoFactorLoginRequest();
            return await twoFactorChallenge.Store(
                form, req,
                sp.GetRequiredService<AppDbContext>(),
                sp.GetRequiredService<TwoFactorAuthenticationProvider>(),
                sp.GetRequiredService<IEventDispatcher>(),
                sp.GetRequiredService<RateLimiter>(),
                sp.GetRequiredService<UrlGenerator>(),
                req.Aborted).ConfigureAwait(false);
        }).Name("two-factor.login.store");
        });
#endif

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Group(auth =>
        {
            auth.Post("/logout", async (_, req) => await login.Destroy(req).ConfigureAwait(false)).Name("logout");

            auth.Get("/email/verify", (sp, req) =>
                verifyPrompt.Show(req, sp.GetRequiredService<UrlGenerator>())).Name("verification.notice");
            auth.Middleware(Throttle.With(6, 1, "verification.send:")).Group(throttled =>
            {
                throttled.Post("/email/verification-notification", async (sp, req) =>
                    await verifyNotify.Store(req, sp.GetRequiredService<UrlGenerator>(), req.Aborted).ConfigureAwait(false)).Name("verification.send");
            });

            auth.Get("/user/confirm-password", (_, req) => confirmPassword.Show(req)).Name("password.confirm");
            auth.Get("/user/confirmed-password-status", (_, req) => confirmStatus.Show(req)).Name("password.confirmation");
            auth.Post("/user/confirm-password", async (sp, req) =>
            {
                var form = await RequestInputReader.ReadAsync<ConfirmPasswordRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors);
                return await confirmPassword.Store(form, req, sp.GetRequiredService<IHasher>(), sp.GetRequiredService<UrlGenerator>()).ConfigureAwait(false);
            }).Name("password.confirm.store");
        });

        router.Web().Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Middleware(Requires.Signed()).Middleware(Throttle.With(6, 1, "verification.verify:")).Group(signed =>
        {
            signed.Get("/email/verify/{id}/{hash}", async (sp, req) =>
                await verifyEmail.Verify(req.RouteParam("id") ?? "", req.RouteParam("hash") ?? "", req, sp.GetRequiredService<UrlGenerator>(), req.Aborted).ConfigureAwait(false))
                .Name("verification.verify");
        });

#if (!noTwoFactor)
        router.Web().Middleware(_ => FeatureGate.TwoFactor).Middleware<AppInertiaMiddleware>().Middleware(Requires.Auth()).Middleware(Requires.PasswordConfirm()).Group(tf =>
        {
            tf.Post("/user/two-factor-authentication", async (sp, req) =>
                await twoFactor.Store(req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<TwoFactorAuthenticationProvider>(), sp.GetRequiredService<IEventDispatcher>(), req.Aborted).ConfigureAwait(false))
                .Name("two-factor.enable");
            tf.Delete("/user/two-factor-authentication", async (sp, req) =>
                await twoFactor.Destroy(req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IEventDispatcher>(), req.Aborted).ConfigureAwait(false))
                .Name("two-factor.disable");
            tf.Post("/user/confirmed-two-factor-authentication", async (sp, req) =>
            {
                var form = await RequestInputReader.ReadAsync<ConfirmTwoFactorRequest>(req, req.Aborted).ConfigureAwait(false);
                if (form is null) return Response.Error("Invalid request.", 400);
                if (LocalizedValidation.Run(form, req) is { Count: > 0 } errors)
                    return Redirect.Back(req).WithErrors(req, errors, bag: "confirmTwoFactorAuthentication");
                return await confirmTwoFactor.Store(form, req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<TwoFactorAuthenticationProvider>(), sp.GetRequiredService<IEventDispatcher>(), req.Aborted).ConfigureAwait(false);
            }).Name("two-factor.confirm");
            tf.Get("/user/two-factor-qr-code", (sp, req) => qrCode.Show(req, sp.GetRequiredService<TwoFactorAuthenticationProvider>(), req.Aborted)).Name("two-factor.qr-code");
            tf.Get("/user/two-factor-secret-key", (sp, req) => secretKey.Show(req, sp.GetRequiredService<TwoFactorAuthenticationProvider>(), req.Aborted)).Name("two-factor.secret-key");
            tf.Get("/user/two-factor-recovery-codes", (sp, req) => recoveryCodes.Index(req, sp.GetRequiredService<TwoFactorAuthenticationProvider>(), req.Aborted)).Name("two-factor.recovery-codes");
            tf.Post("/user/two-factor-recovery-codes", async (sp, req) =>
                await recoveryCodes.Store(req, sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<TwoFactorAuthenticationProvider>(), req.Aborted).ConfigureAwait(false))
                .Name("two-factor.regenerate-recovery-codes");
        });
#endif
    }
}
