using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Hashing;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNetVue.App.Http.InertiaPages;
using LaraNetVue.App.Http.Requests;
using LaraNetVue.App.Models;
using LaraNetVue.Database;

namespace LaraNetVue.App.Http.Controllers.Settings;

public sealed class ProfileController
{
    public ValueTask<Response> Edit(Request request)
        => Inertia.Render(request, new ProfileSettingsPage
        {
            MustVerifyEmail = true,
            Status = request.Session().Get("status"),
        });

    public async Task<Response> Update(
        [FromBody] ProfileUpdateRequest form,
        Request request,
        AppDbContext db,
        UrlGenerator urls,
        CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        var newEmail = form.Email.Trim().ToLowerInvariant();
        if (!string.Equals(user.Email, newEmail, StringComparison.OrdinalIgnoreCase))
            user.EmailVerifiedAt = null;

        user.Name = form.Name.Trim();
        user.Email = newEmail;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return Response.Redirect(urls.Route("profile.edit")).With(request, "status", "profile-updated");
    }

    public async Task<Response> Destroy(
        [FromBody] ProfileDeleteRequest form,
        Request request,
        AppDbContext db,
        CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        await request.Auth().LogoutAsync().ConfigureAwait(false);

        db.Users.Remove(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        request.Session().Invalidate();
        request.Session().RegenerateToken();
        return Redirect.To(request, "/");
    }
}

public sealed class SecurityController
{
    public ValueTask<Response> Edit(Request request, TwoFactorOptions twoFactorOptions)
    {
        var user = request.GetUser<User>()!;
        return Inertia.Render(request, new SecuritySettingsPage
        {
            CanManageTwoFactor = twoFactorOptions.Enabled,
            RequiresConfirmation = twoFactorOptions.Confirm,
            TwoFactorEnabled = ((ITwoFactorAuthenticatable)user).HasEnabledTwoFactorAuthentication(twoFactorOptions.Confirm),
        });
    }

    public async Task<Response> Update(
        [FromBody] PasswordUpdateRequest form,
        Request request,
        AppDbContext db,
        IHasher hasher,
        CancellationToken ct)
    {
        var user = request.GetUser<User>()!;
        user.Password = hasher.Make(form.Password);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        db.Users.Update(user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        return Redirect.Back(request).With(request, "status", "password-updated");
    }
}

public sealed class AppearanceController
{
    public ValueTask<Response> Edit(Request request)
        => Inertia.Render(request, new AppearanceSettingsPage());
}
