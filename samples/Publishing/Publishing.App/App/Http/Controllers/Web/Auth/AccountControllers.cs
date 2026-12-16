using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Publishing.App.App.Http.Requests;
using Publishing.App.App.Services;

namespace Publishing.App.App.Http.Controllers.Web.Auth;

// M17 phase 2: Breeze's auth controllers for the Blade pages (routes/auth.php and the profile routes of web.php),
// on the session guard, the password broker and email verification. The routes and their middleware are in
// WebRoutes; the work is in AccountFlows, which the Vue pages share.

/// <summary>The account pages' view models.</summary>
public sealed record ResetPasswordView(string Token, string Email);

/// <inheritdoc cref="ResetPasswordView"/>
public sealed record ProfileView(string Name, string Email, bool Verified);

/// <summary>Breeze's <c>RegisteredUserController</c>.</summary>
public sealed class RegisteredUserController
{
    [Get("/register")]
    public Response Create(Request request) => Views_Pages_Auth_Register.Render(request);

    [Post("/register")]
    public async Task<Response> Store([FromBody] RegisterRequest form, Request request, UrlGenerator urls)
    {
        await AccountFlows.RegisterAsync(request, form).ConfigureAwait(false);
        return Response.Redirect(urls.Route("dashboard"));
    }
}

/// <summary>Breeze's <c>PasswordResetLinkController</c>.</summary>
public sealed class PasswordResetLinkController
{
    [Get("/forgot-password")]
    public Response Create(Request request) => Views_Pages_Auth_ForgotPassword.Render(request);

    [Post("/forgot-password")]
    public async Task<Response> Store([FromBody] ForgotPasswordRequest form, Request request)
    {
        var status = await AccountFlows.SendResetLinkAsync(request, form.Email).ConfigureAwait(false);
        return status == PasswordBroker.ResetLinkSent
            ? Redirect.Back(request).With(request, "status", request.Trans(status))
            : await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans(status)] }).WithInputAsync(request).ConfigureAwait(false);
    }
}

/// <summary>Breeze's <c>NewPasswordController</c>.</summary>
public sealed class NewPasswordController
{
    [Get("/reset-password/{token}")]
    public Response Create(string token, [FromQuery] ResetPasswordQuery query, Request request)
        => Views_Pages_Auth_ResetPassword.Render(request, new ResetPasswordView(token, query.Email ?? string.Empty));

    [Post("/reset-password")]
    public async Task<Response> Store([FromBody] ResetPasswordRequest form, Request request, UrlGenerator urls)
    {
        var status = await AccountFlows.ResetAsync(request, form).ConfigureAwait(false);
        return status == PasswordBroker.PasswordReset
            ? Response.Redirect(urls.Route("login")).With(request, "status", request.Trans(status))
            : await Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans(status)] }).WithInputAsync(request).ConfigureAwait(false);
    }
}

/// <summary>Breeze's <c>EmailVerificationPromptController</c>, <c>VerifyEmailController</c> and <c>EmailVerificationNotificationController</c>.</summary>
public sealed class EmailVerificationController
{
    [Get("/verify-email")]
    public async Task<Response> Notice(Request request, UrlGenerator urls)
        => await AccountFlows.AccountAsync(request).ConfigureAwait(false) is { } account && account.HasVerifiedEmail()
            ? Redirect.Intended(request, urls.Route("dashboard"))
            : Views_Pages_Auth_VerifyEmail.Render(request);

    /// <summary>The link in the mail (<c>signed</c>, <c>throttle:6,1</c>). The Vue pages share it: it only redirects.</summary>
    [Get("/verify-email/{id}/{hash}")]
    public async Task<Response> Verify(string id, string hash, Request request, UrlGenerator urls)
    {
        if (await AccountFlows.VerifyAsync(request, id, hash).ConfigureAwait(false) is { } denied)
            return denied;
        return Redirect.Intended(request, urls.Route("dashboard") + "?verified=1");
    }

    [Post("/email/verification-notification")]
    public async Task<Response> Send(Request request, UrlGenerator urls)
        => await AccountFlows.ResendVerificationAsync(request).ConfigureAwait(false)
            ? Redirect.Back(request).With(request, "status", request.Trans("messages.account.verification_link_sent"))
            : Redirect.Intended(request, urls.Route("dashboard"));
}

/// <summary>Breeze's <c>ConfirmablePasswordController</c>.</summary>
public sealed class ConfirmablePasswordController
{
    [Get("/confirm-password")]
    public Response Show(Request request) => Views_Pages_Auth_ConfirmPassword.Render(request);

    [Post("/confirm-password")]
    public async Task<Response> Store([FromBody] ConfirmPasswordRequest form, Request request, UrlGenerator urls)
        => await AccountFlows.ConfirmPasswordAsync(request, form.Password).ConfigureAwait(false)
            ? Redirect.Intended(request, urls.Route("dashboard"))
            : Redirect.Back(request).WithErrors(request, new() { ["password"] = [request.Trans("auth.password")] });
}

/// <summary>Breeze's <c>ProfileController</c> and <c>PasswordController</c>, and the dashboard.</summary>
public sealed class ProfileController
{
    [Get("/dashboard")]
    public Response Dashboard(Request request) => Views_Pages_Dashboard.Render(request);

    [Get("/profile")]
    public async Task<Response> Edit(Request request)
    {
        var account = await AccountAsync(request).ConfigureAwait(false);
        return Views_Pages_Profile_Edit.Render(request, new ProfileView(account.Name, account.Email, account.HasVerifiedEmail()));
    }

    [Patch("/profile")]
    public async Task<Response> Update([FromBody] ProfileUpdateRequest form, Request request, UrlGenerator urls)
    {
        if (await AccountFlows.UpdateProfileAsync(request, form).ConfigureAwait(false) is { } errors)
            return await Redirect.Back(request).WithErrors(request, errors).WithInputAsync(request).ConfigureAwait(false);
        return Response.Redirect(urls.Route("profile.edit")).With(request, "status", request.Trans("messages.account.profile_updated"));
    }

    [Put("/password")]
    public async Task<Response> UpdatePassword([FromBody] PasswordUpdateRequest form, Request request)
    {
        await AccountFlows.UpdatePasswordAsync(request, form).ConfigureAwait(false);
        return Redirect.Back(request).With(request, "status", request.Trans("messages.account.password_updated"));
    }

    [Delete("/profile")]
    public async Task<Response> Destroy([FromBody] DeleteAccountRequest form, Request request)
    {
        await AccountFlows.DeleteAsync(request).ConfigureAwait(false);
        return Redirect.To("/");
    }

    private static async Task<Models.AuthorAccount> AccountAsync(Request request)
        => await AccountFlows.AccountAsync(request).ConfigureAwait(false)
           ?? throw new InvalidOperationException("The profile needs a signed-in author.");
}
