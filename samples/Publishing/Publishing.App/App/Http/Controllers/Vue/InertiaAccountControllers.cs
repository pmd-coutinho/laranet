using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Publishing.App.App.Http.InertiaPages;
using Publishing.App.App.Jobs;
using Publishing.App.App.Http.Requests;
using Publishing.App.App.Models;
using Publishing.App.App.Services;

namespace Publishing.App.App.Http.Controllers.Vue;

// M17 phase 2: Breeze's auth controllers for the Vue pages under /inertia. They share AccountFlows with the Blade
// pages. Two links in the mails point at /inertia pages of their own: the reset link (a ResetPassword whose URL is
// inertia.password.reset, sent through the broker's callback) and, through the session's intended URL, the page the
// verification link returns to. The verification link itself is the Blade group's verification.verify: it only
// redirects.

/// <summary>The Vue pages' reset mail: Laravel's <c>ResetPassword</c> with <c>resetUrl()</c> overridden.</summary>
public sealed class InertiaResetPassword(string token) : ResetPassword(token)
{
    protected override string ResetUrl(INotifiable notifiable)
        => Services.GetRequiredService<UrlSigner>().Route(null, "inertia.password.reset",
            [("token", Token), ("email", ((ICanResetPassword)notifiable).GetEmailForPasswordReset())]);
}

public sealed class InertiaRegisteredUserController
{
    [Get("/inertia/register")]
    public ValueTask<Response> Create(Request request) => Inertia.Render(request, new RegisterPage());

    [Post("/inertia/register")]
    public async Task<Response> Store([FromBody] RegisterRequest form, Request request, UrlGenerator urls)
    {
        await AccountFlows.RegisterAsync(request, form).ConfigureAwait(false);
        return Response.Redirect(urls.Route("inertia.dashboard"));
    }
}

public sealed class InertiaPasswordResetController
{
    [Get("/inertia/forgot-password")]
    public ValueTask<Response> Create(Request request) => Inertia.Render(request, new ForgotPasswordPage());

    [Post("/inertia/forgot-password")]
    public async Task<Response> Store([FromBody] ForgotPasswordRequest form, Request request)
    {
        // Password::sendResetLink($credentials, $callback): the callback mails the Vue page's link. Laravel dispatches
        // PasswordResetLinkSent only when it sends the default notification itself, so the callback does not either.
        var status = await AccountFlows.SendResetLinkAsync(request, form.Email, async (user, token) =>
        {
            // After the response, as AuthorAccount sends the Blade pages' link, so the answer's time shows nothing.
            await request.Bus().DispatchAfterResponseAsync(SendAccountMail.To((AuthorAccount)user, new InertiaResetPassword(token))).ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);
        return status == PasswordBroker.ResetLinkSent
            ? Redirect.Back(request).InertiaFlash(request, "status", request.Trans(status))
            : await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans(status)] }).WithInputAsync(request).ConfigureAwait(false);
    }

    [Get("/inertia/reset-password/{token}")]
    public ValueTask<Response> Edit(string token, [FromQuery] ResetPasswordQuery query, Request request)
        => Inertia.Render(request, new ResetPasswordPage { Token = token, Email = query.Email ?? string.Empty });

    [Post("/inertia/reset-password")]
    public async Task<Response> Update([FromBody] ResetPasswordRequest form, Request request, UrlGenerator urls)
    {
        var status = await AccountFlows.ResetAsync(request, form).ConfigureAwait(false);
        return status == PasswordBroker.PasswordReset
            ? Response.Redirect(urls.Route("inertia.login")).InertiaFlash(request, "status", request.Trans(status))
            : await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans(status)] }).WithInputAsync(request).ConfigureAwait(false);
    }
}

public sealed class InertiaEmailVerificationController
{
    [Get("/inertia/verify-email")]
    public async Task<Response> Notice(Request request, UrlGenerator urls)
        => await AccountFlows.AccountAsync(request).ConfigureAwait(false) is { } account && account.HasVerifiedEmail()
            ? Redirect.Intended(request, urls.Route("inertia.dashboard"))
            : await Inertia.Render(request, new VerifyEmailPage()).ConfigureAwait(false);

    [Post("/inertia/email/verification-notification")]
    public async Task<Response> Send(Request request, UrlGenerator urls)
        => await AccountFlows.ResendVerificationAsync(request).ConfigureAwait(false)
            ? Redirect.Back(request).InertiaFlash(request, "status", request.Trans("messages.account.verification_link_sent"))
            : Redirect.Intended(request, urls.Route("inertia.dashboard"));
}

public sealed class InertiaConfirmablePasswordController
{
    [Get("/inertia/confirm-password")]
    public ValueTask<Response> Show(Request request) => Inertia.Render(request, new ConfirmPasswordPage());

    [Post("/inertia/confirm-password")]
    public async Task<Response> Store([FromBody] ConfirmPasswordRequest form, Request request, UrlGenerator urls)
        => await AccountFlows.ConfirmPasswordAsync(request, form.Password).ConfigureAwait(false)
            ? Redirect.Intended(request, urls.Route("inertia.dashboard"))
            : Redirect.Back(request).WithErrors(request, new() { ["password"] = [request.Trans("auth.password")] });
}

public sealed class InertiaProfileController
{
    [Get("/inertia/dashboard")]
    public ValueTask<Response> Dashboard(Request request) => Inertia.Render(request, new DashboardPage());

    [Get("/inertia/profile")]
    public async Task<Response> Edit(Request request)
    {
        var account = await AccountFlows.AccountAsync(request).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("The profile needs a signed-in author.");
        return await Inertia.Render(request, new ProfileEditPage { Name = account.Name, Email = account.Email, Verified = account.HasVerifiedEmail() }).ConfigureAwait(false);
    }

    [Patch("/inertia/profile")]
    public async Task<Response> Update([FromBody] ProfileUpdateRequest form, Request request, UrlGenerator urls)
    {
        if (await AccountFlows.UpdateProfileAsync(request, form).ConfigureAwait(false) is { } errors)
            return await Redirect.Back(request).WithErrors(request, errors).WithInputAsync(request).ConfigureAwait(false);
        return Response.Redirect(urls.Route("inertia.profile.edit")).InertiaFlash(request, "status", request.Trans("messages.account.profile_updated"));
    }

    [Put("/inertia/password")]
    public async Task<Response> UpdatePassword([FromBody] PasswordUpdateRequest form, Request request)
    {
        await AccountFlows.UpdatePasswordAsync(request, form).ConfigureAwait(false);
        return Redirect.Back(request).InertiaFlash(request, "status", request.Trans("messages.account.password_updated"));
    }

    [Delete("/inertia/profile")]
    public async Task<Response> Destroy([FromBody] DeleteAccountRequest form, Request request)
    {
        await AccountFlows.DeleteAsync(request).ConfigureAwait(false);
        Inertia.ClearHistory(request);
        return Redirect.To("/inertia");
    }
}
