using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNetVue.App.Http.InertiaPages;
using LaraNetVue.App.Http.Requests;
using LaraNetVue.App.Models;
using LaraNetVue.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetVue.App.Http.Controllers.Auth;

public sealed class AuthenticatedSessionController
{
    public ValueTask<Response> Create(Request request)
        => Inertia.Render(request, new LoginPage
        {
            Status = request.Session().Get("status"),
            CanResetPassword = true,
#if (noRegister)
            CanRegister = false,
#else
            // config/fortify.json "registration": false hides the link and the register routes answer 404.
            CanRegister = LaraNetVue.App.Support.KitConfig.Flag(request.Services, "fortify.registration", true),
#endif
        });

    public async Task<Response> Store(
        LoginRequest form,
        Request request,
        AppDbContext db,
        IHasher hasher,
        LoginRateLimiter limiter,
        TwoFactorOptions twoFactorOptions,
        UrlGenerator urls,
        CancellationToken ct)
    {
        if (await limiter.EnsureIsNotRateLimitedAsync(request, form.Email).ConfigureAwait(false) is { } throttled)
            return Redirect.Back(request).WithErrors(request, throttled);

        var email = form.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct).ConfigureAwait(false);
        if (user is null || !hasher.Check(form.Password, user.Password))
        {
            await limiter.HitAsync(request, email).ConfigureAwait(false);
            return Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans("auth.failed")] });
        }

        await limiter.ClearAsync(request, email).ConfigureAwait(false);

#if (!noTwoFactor)
        if (twoFactorOptions.Enabled && ((ITwoFactorAuthenticatable)user).HasEnabledTwoFactorAuthentication(twoFactorOptions.Confirm))
        {
            request.Session().Put("login.id", user.Id.ToString(CultureInfo.InvariantCulture));
            request.Session().Put("login.remember", form.Remember ? "1" : "0");
            return Response.Redirect(urls.Route("two-factor.login"));
        }
#endif

        await request.Auth().LoginAsync(user, form.Remember).ConfigureAwait(false);
        return Redirect.Intended(request, urls.Route("dashboard"));
    }

    public async Task<Response> Destroy(Request request)
    {
        await request.Auth().LogoutAsync().ConfigureAwait(false);
        request.Session().Invalidate();
        request.Session().RegenerateToken();
        return Redirect.To(request, "/");
    }
}

#if (!noRegister)
public sealed class RegisteredUserController
{
    public ValueTask<Response> Create(Request request)
        => Inertia.Render(request, new RegisterPage());

    public async Task<Response> Store(
        RegisterRequest form,
        Request request,
        AppDbContext db,
        IHasher hasher,
        IEventDispatcher events,
        UrlGenerator urls,
        CancellationToken ct)
    {
        var user = new User
        {
            Name = form.Name.Trim(),
            Email = form.Email.Trim().ToLowerInvariant(),
            Password = hasher.Make(form.Password),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        if (events is EventDispatcher dispatcher)
            await dispatcher.DispatchAsync(new Registered(user), request.Services, ct).ConfigureAwait(false);
        else
            events.Dispatch(new Registered(user));

        await request.Auth().LoginAsync(user, remember: false).ConfigureAwait(false);
        return Response.Redirect(urls.Route("dashboard"));
    }
}
#endif

public sealed class PasswordResetLinkController
{
    public ValueTask<Response> Create(Request request)
        => Inertia.Render(request, new ForgotPasswordPage { Status = request.Session().Get("status") });

    public async Task<Response> Store(ForgotPasswordRequest form, Request request, CancellationToken ct)
    {
        var credentials = new Dictionary<string, string?> { ["email"] = form.Email.Trim().ToLowerInvariant() };
        var status = await request.Passwords().SendResetLinkAsync(credentials, ct: ct).ConfigureAwait(false);
        return status == PasswordBroker.ResetLinkSent
            ? Redirect.Back(request).With(request, "status", request.Trans(status))
            : Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans(status)] });
    }
}

public sealed class NewPasswordController
{
    public ValueTask<Response> Create(string token, ResetPasswordQuery query, Request request)
        => Inertia.Render(request, new ResetPasswordPage { Token = token, Email = query.Email ?? string.Empty });

    public async Task<Response> Store(
        ResetPasswordRequest form,
        Request request,
        AppDbContext db,
        IHasher hasher,
        IEventDispatcher events,
        UrlGenerator urls,
        CancellationToken ct)
    {
        var credentials = new Dictionary<string, string?>
        {
            ["email"] = form.Email.Trim().ToLowerInvariant(),
            ["password"] = form.Password,
            ["token"] = form.Token,
        };
        var status = await request.Passwords().ResetAsync(credentials, async (user, password) =>
        {
            var model = (User)user;
            model.Password = hasher.Make(password);
            model.RememberToken = Guid.NewGuid().ToString("N");
            model.UpdatedAt = DateTimeOffset.UtcNow;
            db.Users.Update(model);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (events is EventDispatcher dispatcher)
                await dispatcher.DispatchAsync(new PasswordReset(model), request.Services, ct).ConfigureAwait(false);
            else
                events.Dispatch(new PasswordReset(model));
        }, ct).ConfigureAwait(false);

        return status == PasswordBroker.PasswordReset
            ? Response.Redirect(urls.Route("login")).With(request, "status", request.Trans(status))
            : Redirect.Back(request).WithErrors(request, new() { ["email"] = [request.Trans(status)] });
    }
}

public sealed class EmailVerificationPromptController
{
    public ValueTask<Response> Show(Request request, UrlGenerator urls)
    {
        var user = request.GetUser<User>();
        if (user is not null && user.HasVerifiedEmail())
            return ValueTask.FromResult(Redirect.Intended(request, urls.Route("dashboard")));
        return Inertia.Render(request, new VerifyEmailPage { Status = request.Session().Get("status") });
    }
}

public sealed class VerifyEmailController
{
    public async Task<Response> Verify(string id, string hash, Request request, UrlGenerator urls, CancellationToken ct)
    {
        var user = request.GetUser<User>();
        if (user is not null && user.HasVerifiedEmail())
            return Redirect.Intended(request, urls.Route("dashboard") + "?verified=1");

        if (await EmailVerification.AuthorizeAsync(request, id, hash).ConfigureAwait(false) is { } denied)
            return denied;

        await EmailVerification.FulfillAsync(request, ct).ConfigureAwait(false);
        return Redirect.Intended(request, urls.Route("dashboard") + "?verified=1");
    }
}

public sealed class EmailVerificationNotificationController
{
    public async Task<Response> Store(Request request, UrlGenerator urls, CancellationToken ct)
    {
        var user = request.GetUser<User>();
        if (user is not null && user.HasVerifiedEmail())
            return Redirect.Intended(request, urls.Route("dashboard"));

        if (user is not null)
            await ((IMustVerifyEmail)user).SendEmailVerificationNotificationAsync(request.Services, ct).ConfigureAwait(false);

        return Redirect.Back(request).With(request, "status", "verification-link-sent");
    }
}

public sealed class ConfirmablePasswordController
{
    public ValueTask<Response> Show(Request request)
        => Inertia.Render(request, new ConfirmPasswordPage());

    public ValueTask<Response> Store(ConfirmPasswordRequest form, Request request, IHasher hasher, UrlGenerator urls)
    {
        var user = request.GetUser<User>();
        if (user is null || !hasher.Check(form.Password, user.Password))
            return ValueTask.FromResult(Redirect.Back(request).WithErrors(request, new() { ["password"] = [request.Trans("auth.password")] }));

        request.PasswordConfirmed();
        return ValueTask.FromResult(Redirect.Intended(request, urls.Route("dashboard")));
    }
}

public sealed class ConfirmedPasswordStatusController
{
    public ValueTask<Response> Show(Request request)
    {
        var options = request.Services.GetService<AuthOptions>();
        var defaultTimeout = (int)(options?.PasswordTimeout ?? TimeSpan.FromSeconds(10800)).TotalSeconds;
        var timeout = int.TryParse(request.Query("seconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var querySeconds)
            ? querySeconds
            : defaultTimeout;
        var now = (request.Services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        var confirmed = long.TryParse(
                request.Session().Get(RequirePassword.ConfirmedAtKey),
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var confirmedAt)
            && now - confirmedAt <= timeout;
        return ValueTask.FromResult(Response.Json(
            new ConfirmedPasswordStatusResponse(confirmed),
            TwoFactorJsonContext.Default.ConfirmedPasswordStatusResponse));
    }
}
