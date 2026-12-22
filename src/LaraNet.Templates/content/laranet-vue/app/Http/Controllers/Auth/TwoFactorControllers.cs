using System.Globalization;
using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNetVue.App.Http.InertiaPages;
using LaraNetVue.App.Http.Requests;
using LaraNetVue.App.Models;
using LaraNetVue.Database;
using Microsoft.EntityFrameworkCore;

namespace LaraNetVue.App.Http.Controllers.Auth;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ConfirmedPasswordStatusResponse))]
#if (!noTwoFactor)
[JsonSerializable(typeof(TwoFactorQrResponse))]
[JsonSerializable(typeof(TwoFactorSecretResponse))]
[JsonSerializable(typeof(string[]))]
#endif
internal sealed partial class TwoFactorJsonContext : JsonSerializerContext;

internal sealed record ConfirmedPasswordStatusResponse(bool Confirmed);
#if (!noTwoFactor)
internal sealed record TwoFactorQrResponse(string Svg, string Url);
internal sealed record TwoFactorSecretResponse(string SecretKey);

public sealed class TwoFactorAuthenticatedSessionController
{
    public async Task<Response> Create(Request request, AppDbContext db, UrlGenerator urls, CancellationToken ct)
    {
        var user = await ResolveChallengedUserAsync(request, db, ct).ConfigureAwait(false);
        if (user is null)
            return Response.Redirect(urls.Route("login"));
        return await Inertia.Render(request, new TwoFactorChallengePage()).ConfigureAwait(false);
    }

    public async Task<Response> Store(
        [FromBody] TwoFactorLoginRequest form,
        Request request,
        AppDbContext db,
        TwoFactorAuthenticationProvider twoFactor,
        IEventDispatcher events,
        RateLimiter limiter,
        UrlGenerator urls,
        CancellationToken ct)
    {
        var rawLoginId = request.Session().Get("login.id");
        var user = await ResolveChallengedUserAsync(request, db, ct).ConfigureAwait(false);
        if (user is null || string.IsNullOrEmpty(user.TwoFactorSecret) || string.IsNullOrEmpty(rawLoginId))
            return Response.Redirect(urls.Route("login"));

        var throttleKey = "two-factor:" + rawLoginId;
        if (await limiter.TooManyAttemptsAsync(throttleKey, 5, ct).ConfigureAwait(false))
        {
            var seconds = await limiter.AvailableInAsync(throttleKey, ct).ConfigureAwait(false);
            return Response.Text($"Too many two-factor attempts. Please try again in {seconds} seconds.", 429);
        }

        if (!string.IsNullOrWhiteSpace(form.RecoveryCode))
        {
            if (string.IsNullOrEmpty(user.TwoFactorRecoveryCodes))
            {
                await limiter.HitAsync(throttleKey, 60, ct).ConfigureAwait(false);
                return Response.Redirect(urls.Route("two-factor.login")).WithErrors(request, new() { ["recovery_code"] = ["The provided two factor recovery code was invalid."] });
            }

            var stored = twoFactor.DecryptRecoveryCodes(user.TwoFactorRecoveryCodes);
            if (!RecoveryCodes.TryConsumeAndReplace(stored, form.RecoveryCode, out var updated, out var replaced))
            {
                await limiter.HitAsync(throttleKey, 60, ct).ConfigureAwait(false);
                events.Dispatch(new TwoFactorAuthenticationFailed(user));
                return Response.Redirect(urls.Route("two-factor.login")).WithErrors(request, new() { ["recovery_code"] = ["The provided two factor recovery code was invalid."] });
            }

            user.TwoFactorRecoveryCodes = twoFactor.EncryptRecoveryCodes(updated);
            user.UpdatedAt = DateTimeOffset.UtcNow;
            db.Users.Update(user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            events.Dispatch(new RecoveryCodeReplaced(user, replaced!));
        }
        else
        {
            var plainSecret = twoFactor.DecryptSecret(user.TwoFactorSecret);
            if (!await twoFactor.VerifyAsync(plainSecret, form.Code, ct).ConfigureAwait(false))
            {
                await limiter.HitAsync(throttleKey, 60, ct).ConfigureAwait(false);
                events.Dispatch(new TwoFactorAuthenticationFailed(user));
                return Response.Redirect(urls.Route("two-factor.login")).WithErrors(request, new() { ["code"] = ["The provided two factor authentication code was invalid."] });
            }
            events.Dispatch(new ValidTwoFactorAuthenticationCodeProvided(user));
        }

        await limiter.ClearAsync(throttleKey, ct).ConfigureAwait(false);

        var remember = request.Session().Pull("login.remember") == "1";
        request.Session().Remove("login.id");
        await request.Auth().LoginAsync(user, remember).ConfigureAwait(false);
        return Redirect.Intended(request, urls.Route("dashboard"));
    }

    private static async Task<User?> ResolveChallengedUserAsync(Request request, AppDbContext db, CancellationToken ct)
    {
        if (request.Session().Get("login.id") is not { Length: > 0 } rawId || !long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            return null;
        return await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);
    }
}

public sealed class TwoFactorAuthenticationController
{
    public async Task<Response> Store(
        Request request,
        AppDbContext db,
        TwoFactorAuthenticationProvider twoFactor,
        IEventDispatcher events,
        CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        var secret = twoFactor.GenerateSecretKey();
        var codes = twoFactor.GenerateRecoveryCodes();

        user.TwoFactorSecret = twoFactor.EncryptSecret(secret);
        user.TwoFactorRecoveryCodes = twoFactor.EncryptRecoveryCodes(codes);
        user.TwoFactorConfirmedAt = null;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        events.Dispatch(new TwoFactorAuthenticationEnabled(user));
        return Redirect.Back(request).With(request, "status", "two-factor-authentication-enabled");
    }

    public async Task<Response> Destroy(
        Request request,
        AppDbContext db,
        IEventDispatcher events,
        CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        user.TwoFactorSecret = null;
        user.TwoFactorRecoveryCodes = null;
        user.TwoFactorConfirmedAt = null;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        events.Dispatch(new TwoFactorAuthenticationDisabled(user));
        return Redirect.Back(request).With(request, "status", "two-factor-authentication-disabled");
    }
}

public sealed class ConfirmedTwoFactorAuthenticationController
{
    public async Task<Response> Store(
        [FromBody] ConfirmTwoFactorRequest form,
        Request request,
        AppDbContext db,
        TwoFactorAuthenticationProvider twoFactor,
        IEventDispatcher events,
        CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        if (string.IsNullOrEmpty(user.TwoFactorSecret))
        {
            return Redirect.Back(request).WithErrors(
                request,
                new() { ["code"] = ["The provided two factor authentication code was invalid."] },
                bag: "confirmTwoFactorAuthentication");
        }

        var plainSecret = twoFactor.DecryptSecret(user.TwoFactorSecret);
        if (!await twoFactor.VerifyAsync(plainSecret, form.Code, ct).ConfigureAwait(false))
        {
            return Redirect.Back(request).WithErrors(
                request,
                new() { ["code"] = ["The provided two factor authentication code was invalid."] },
                bag: "confirmTwoFactorAuthentication");
        }

        user.TwoFactorConfirmedAt = DateTimeOffset.UtcNow;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        events.Dispatch(new TwoFactorAuthenticationConfirmed(user));
        return Redirect.Back(request).With(request, "status", "two-factor-authentication-confirmed");
    }
}

public sealed class TwoFactorQrCodeController
{
    public ValueTask<Response> Show(Request request, TwoFactorAuthenticationProvider twoFactor, CancellationToken _)
    {
        var user = request.GetUser<User>()!;
        if (string.IsNullOrEmpty(user.TwoFactorSecret))
            return ValueTask.FromResult(Response.Json("[]", 200));

        var secret = twoFactor.DecryptSecret(user.TwoFactorSecret);
        var url = twoFactor.QrCodeUrl(user.GetTwoFactorEmail(), secret);
        var svg = twoFactor.RenderQrCodeSvg(url);
        return ValueTask.FromResult(Response.Json(new TwoFactorQrResponse(svg, url), TwoFactorJsonContext.Default.TwoFactorQrResponse));
    }
}

public sealed class TwoFactorSecretKeyController
{
    public ValueTask<Response> Show(Request request, TwoFactorAuthenticationProvider twoFactor, CancellationToken _)
    {
        var user = request.GetUser<User>()!;
        if (string.IsNullOrEmpty(user.TwoFactorSecret))
            return ValueTask.FromResult(Response.NotFound());

        var secret = twoFactor.DecryptSecret(user.TwoFactorSecret);
        return ValueTask.FromResult(Response.Json(new TwoFactorSecretResponse(secret), TwoFactorJsonContext.Default.TwoFactorSecretResponse));
    }
}

public sealed class RecoveryCodeController
{
    public ValueTask<Response> Index(Request request, TwoFactorAuthenticationProvider twoFactor, CancellationToken _)
    {
        var user = request.GetUser<User>()!;
        if (string.IsNullOrEmpty(user.TwoFactorRecoveryCodes))
            return ValueTask.FromResult(Response.Json("[]", 200));

        var codes = twoFactor.DecryptRecoveryCodes(user.TwoFactorRecoveryCodes);
        return ValueTask.FromResult(Response.Json(codes, TwoFactorJsonContext.Default.StringArray));
    }

    public async Task<Response> Store(Request request, AppDbContext db, TwoFactorAuthenticationProvider twoFactor, CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        var codes = twoFactor.GenerateRecoveryCodes();
        user.TwoFactorRecoveryCodes = twoFactor.EncryptRecoveryCodes(codes);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return Redirect.Back(request).With(request, "status", "recovery-codes-generated");
    }
}
#endif
