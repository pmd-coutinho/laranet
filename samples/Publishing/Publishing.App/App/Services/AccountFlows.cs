using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Support;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Core.Localization;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Publishing.App.App.Http.Requests;
using Publishing.App.App.Models;

namespace Publishing.App.App.Services;

/// <summary>
/// M17 phase 2: what Breeze's auth controllers do, shared by the Blade pages and the Vue pages (which differ only in
/// what they render and where they redirect). Each method follows the Breeze controller it names.
/// </summary>
public static class AccountFlows
{
    /// <summary>The signed-in author's account, or null.</summary>
    public static async ValueTask<AuthorAccount?> AccountAsync(Request request)
        => await request.Auth().UserAsync().ConfigureAwait(false) as AuthorAccount;

    /// <summary>
    /// <c>RegisteredUserController::store</c>: creates the author with <c>Hash::make</c>, dispatches
    /// <see cref="Registered"/> (whose listener mails the verification link) and signs them in.
    /// </summary>
    public static async ValueTask<AuthorAccount> RegisterAsync(Request request, RegisterRequest form)
    {
        var hasher = request.Services.GetRequiredService<IHasher>();
        var accounts = Provider(request);
        var account = await accounts.CreateAsync(form.Name, form.Email, hasher.Make(form.Password), request.Aborted).ConfigureAwait(false);
        await request.Events().DispatchAsync(new Registered(account), request.Aborted).ConfigureAwait(false);
        await request.Auth().LoginAsync(account).ConfigureAwait(false);
        return account;
    }

    /// <summary>
    /// <c>PasswordResetLinkController::store</c>: <c>Password::sendResetLink($request-&gt;only('email'))</c>. A
    /// <paramref name="callback"/> sends the link itself (the Vue pages mail a link to their own reset page).
    /// </summary>
    public static ValueTask<string> SendResetLinkAsync(Request request, string email, Func<ICanResetPassword, string, ValueTask<string?>>? callback = null)
    {
        _ = request.Bus(); // ties the scope's bus to this response, for the reset mail sent after it (AuthorAccount)
        return request.Passwords().SendResetLinkAsync(Credentials.Of(("email", email)), callback, request.Aborted);
    }

    /// <summary>
    /// <c>NewPasswordController::store</c>: <c>Password::reset(...)</c> whose callback stores the new hash and a new
    /// remember token, saves, and dispatches <see cref="PasswordReset"/>.
    /// </summary>
    public static ValueTask<string> ResetAsync(Request request, ResetPasswordRequest form)
    {
        var hasher = request.Services.GetRequiredService<IHasher>();
        var accounts = Provider(request);
        return request.Passwords().ResetAsync(
            Credentials.Of(("email", form.Email), ("password", form.Password), ("password_confirmation", form.PasswordConfirmation), ("token", form.Token)),
            async (user, password) =>
            {
                var account = (AuthorAccount)user;
                account.PasswordHash = hasher.Make(password);
                account.RememberToken = Str.Random(60);
                await ((IUserProvider)accounts).SaveAsync(account, request.Aborted).ConfigureAwait(false);
                await request.Events().DispatchAsync(new PasswordReset(account), request.Aborted).ConfigureAwait(false);
            },
            request.Aborted);
    }

    /// <summary>
    /// <c>ConfirmablePasswordController::store</c>: <c>Auth::guard('web')-&gt;validate()</c> with the author's email and
    /// the password, then <c>auth.password_confirmed_at</c>. False is <c>auth.password</c> on the password field.
    /// </summary>
    public static async ValueTask<bool> ConfirmPasswordAsync(Request request, string password)
    {
        if (await AccountAsync(request).ConfigureAwait(false) is not { } account)
            return false;
        if (!await request.Auth().Guard("web").ValidateAsync(Credentials.Of(("email", account.Email), ("password", password))).ConfigureAwait(false))
            return false;
        request.PasswordConfirmed();
        return true;
    }

    /// <summary>
    /// <c>ProfileController::update</c>: the email must be unique among the other authors; a new email clears
    /// <c>email_verified_at</c> (<c>isDirty('email')</c>). Null on success, else the errors.
    /// </summary>
    public static async ValueTask<Dictionary<string, string[]>?> UpdateProfileAsync(Request request, ProfileUpdateRequest form)
    {
        var account = await AccountAsync(request).ConfigureAwait(false) ?? throw new InvalidOperationException("The profile needs a signed-in author.");
        var dataSource = request.Services.GetRequiredService<NpgsqlDataSource>();
        await using (var command = dataSource.CreateCommand("SELECT count(*) FROM authors WHERE email = $1 AND id <> $2"))
        {
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = form.Email });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = account.Id });
            if ((long)(await command.ExecuteScalarAsync(request.Aborted).ConfigureAwait(false) ?? 0L) > 0)
                return new() { ["email"] = [request.Trans("validation.unique", ("attribute", "email"))] };
        }
        account.NewName = form.Name;
        account.NewEmail = form.Email;
        if (!string.Equals(form.Email, account.Email, StringComparison.Ordinal))
            account.EmailVerifiedAt = null;
        await ((IUserProvider)Provider(request)).SaveAsync(account, request.Aborted).ConfigureAwait(false);
        return null;
    }

    /// <summary><c>PasswordController::update</c>: the rules checked the current password; store the new hash.</summary>
    public static async ValueTask UpdatePasswordAsync(Request request, PasswordUpdateRequest form)
    {
        var account = await AccountAsync(request).ConfigureAwait(false) ?? throw new InvalidOperationException("The password form needs a signed-in author.");
        account.PasswordHash = request.Services.GetRequiredService<IHasher>().Make(form.Password!);
        await ((IUserProvider)Provider(request)).SaveAsync(account, request.Aborted).ConfigureAwait(false);
    }

    /// <summary><c>ProfileController::destroy</c>: sign out, delete, invalidate the session.</summary>
    public static async ValueTask DeleteAsync(Request request)
    {
        var account = await AccountAsync(request).ConfigureAwait(false) ?? throw new InvalidOperationException("Deleting needs a signed-in author.");
        await request.Auth().LogoutAsync().ConfigureAwait(false);
        await Provider(request).DeleteAsync(account, request.Aborted).ConfigureAwait(false);
        request.Session().Invalidate();
    }

    /// <summary>
    /// <c>VerifyEmailController</c> with <c>EmailVerificationRequest</c>: a 403 when the link is not the signed-in
    /// author's, else marks them verified (dispatching <see cref="Verified"/>) and returns null.
    /// </summary>
    public static async ValueTask<Response?> VerifyAsync(Request request, string id, string hash)
    {
        if (await EmailVerification.AuthorizeAsync(request, id, hash).ConfigureAwait(false) is { } denied)
            return denied;
        await EmailVerification.FulfillAsync(request, request.Aborted).ConfigureAwait(false);
        return null;
    }

    /// <summary><c>EmailVerificationNotificationController::store</c>: false when the author is already verified.</summary>
    public static async ValueTask<bool> ResendVerificationAsync(Request request)
    {
        if (await AccountAsync(request).ConfigureAwait(false) is not { } account || account.HasVerifiedEmail())
            return false;
        await ((IMustVerifyEmail)account).SendEmailVerificationNotificationAsync(request.Services, request.Aborted).ConfigureAwait(false);
        return true;
    }

    private static AuthorAccounts Provider(Request request)
        => request.Auth().Guard("web").Provider as AuthorAccounts
           ?? throw new InvalidOperationException("The account pages need the database's AuthorAccounts provider.");
}
