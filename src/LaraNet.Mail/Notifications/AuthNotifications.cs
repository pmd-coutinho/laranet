// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Auth\Notifications\ResetPassword and VerifyEmail (their mail lines).
// See THIRD-PARTY-NOTICES.md.
using LaraNet.Core.Auth;
using LaraNet.Core.Web;
using LaraNet.Mail;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Notifications;

/// <summary>
/// Laravel's <c>Illuminate\Auth\Notifications\ResetPassword</c>: the mail with the password reset link, sent by
/// <c>PasswordBroker.SendResetLinkAsync</c> through <see cref="ICanResetPassword.SendPasswordResetNotificationAsync"/>.
/// The link is <c>route('password.reset', ['token' =&gt; ..., 'email' =&gt; ...])</c> under <c>APP_URL</c>.
/// <see cref="CreateUrlUsing"/> and <see cref="ToMailUsing"/> change it for every send, as in Laravel; a subclass can
/// override <see cref="ResetUrl"/> or <see cref="BuildMailMessage"/> instead.
/// </summary>
public class ResetPassword(string token) : Notification, IMailNotification
{
    private static Func<INotifiable, string, string>? s_createUrl;
    private static Func<INotifiable, string, MailMessage>? s_toMail;

    /// <summary>The plain reset token (<c>$token</c>).</summary>
    public string Token { get; } = token ?? throw new ArgumentNullException(nameof(token));

    /// <summary><c>ResetPassword::createUrlUsing($callback)</c>: the link for (notifiable, token); null restores the default.</summary>
    public static void CreateUrlUsing(Func<INotifiable, string, string>? callback) => s_createUrl = callback;

    /// <summary><c>ResetPassword::toMailUsing($callback)</c>: the whole message for (notifiable, token); null restores the default.</summary>
    public static void ToMailUsing(Func<INotifiable, string, MailMessage>? callback) => s_toMail = callback;

    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

    public MailMessage ToMail(INotifiable notifiable)
        => s_toMail is { } toMail ? toMail(notifiable, Token) : BuildMailMessage(ResetUrl(notifiable));

    /// <summary><c>buildMailMessage($url)</c>: Laravel's four lines and button, translated.</summary>
    protected virtual MailMessage BuildMailMessage(string url) => new MailMessage()
        .Subject(Lang.Get("Reset Password Notification"))
        .Line(Lang.Get("You are receiving this email because we received a password reset request for your account."))
        .Action(Lang.Get("Reset Password"), url)
        .Line(Lang.Get("This password reset link will expire in :count minutes.", ("count", ExpireMinutes())))
        .Line(Lang.Get("If you did not request a password reset, no further action is required."));

    /// <summary>
    /// <c>resetUrl($notifiable)</c>: <c>url(route('password.reset', ['token' =&gt; $token, 'email' =&gt; $email], false))</c>,
    /// rooted at <c>APP_URL</c> (<see cref="UrlSigner.Root"/>, else <see cref="MailOptions.AppUrl"/>).
    /// </summary>
    protected virtual string ResetUrl(INotifiable notifiable)
    {
        if (s_createUrl is { } createUrl)
            return createUrl(notifiable, Token);
        var email = (notifiable as ICanResetPassword)?.GetEmailForPasswordReset()
            ?? throw new InvalidOperationException($"{notifiable.GetType().Name} must implement ICanResetPassword to get a ResetPassword link.");
        return AuthMailUrls.Signer(Services).Route(null, "password.reset", [("token", Token), ("email", email)]);
    }

    /// <summary><c>config('auth.passwords.'.config('auth.defaults.passwords').'.expire')</c>.</summary>
    protected int? ExpireMinutes()
    {
        var options = Services.GetService<AuthOptions>();
        return options is not null && options.PasswordBrokers.TryGetValue(options.DefaultPasswords, out var broker) ? broker.Expire : null;
    }

    /// <summary>The services of the send in progress.</summary>
    protected IServiceProvider Services => NotificationScope.Current?.Services
        ?? throw new InvalidOperationException("ResetPassword builds its link while it is being sent: send it through INotificationDispatcher.");
}

/// <summary>
/// Laravel's <c>Illuminate\Auth\Notifications\VerifyEmail</c>: the mail with the email verification link, a
/// temporary signed URL to <c>verification.verify</c> (<c>{id}/{hash}</c>, the user's key and the SHA-1 of the
/// address) valid <c>auth.verification.expire</c> minutes. <see cref="CreateUrlUsing"/> and <see cref="ToMailUsing"/>
/// change it for every send, as in Laravel.
/// </summary>
public class VerifyEmail : Notification, IMailNotification
{
    private static Func<INotifiable, string>? s_createUrl;
    private static Func<INotifiable, string, MailMessage>? s_toMail;

    /// <summary><c>VerifyEmail::createUrlUsing($callback)</c>: the link for a notifiable; null restores the default.</summary>
    public static void CreateUrlUsing(Func<INotifiable, string>? callback) => s_createUrl = callback;

    /// <summary><c>VerifyEmail::toMailUsing($callback)</c>: the message for (notifiable, url); null restores the default.</summary>
    public static void ToMailUsing(Func<INotifiable, string, MailMessage>? callback) => s_toMail = callback;

    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

    public MailMessage ToMail(INotifiable notifiable)
    {
        var url = VerificationUrl(notifiable);
        return s_toMail is { } toMail ? toMail(notifiable, url) : BuildMailMessage(url);
    }

    /// <summary><c>buildMailMessage($url)</c>.</summary>
    protected virtual MailMessage BuildMailMessage(string url) => new MailMessage()
        .Subject(Lang.Get("Verify Email Address"))
        .Line(Lang.Get("Please click the button below to verify your email address."))
        .Action(Lang.Get("Verify Email Address"), url)
        .Line(Lang.Get("If you did not create an account, no further action is required."));

    /// <summary>
    /// <c>verificationUrl($notifiable)</c>: <c>URL::temporarySignedRoute('verification.verify', now + expire,
    /// ['id' =&gt; $notifiable-&gt;getKey(), 'hash' =&gt; sha1($email)])</c>, rooted at <c>APP_URL</c>.
    /// </summary>
    protected virtual string VerificationUrl(INotifiable notifiable)
    {
        if (s_createUrl is { } createUrl)
            return createUrl(notifiable);
        var email = (notifiable as IMustVerifyEmail)?.GetEmailForVerification()
            ?? throw new InvalidOperationException($"{notifiable.GetType().Name} must implement IMustVerifyEmail to get a VerifyEmail link.");
        var services = Services;
        var expire = services.GetService<AuthOptions>()?.VerificationExpire ?? 60;
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        return AuthMailUrls.Signer(services).TemporarySignedRoute(null, "verification.verify", now.AddMinutes(expire),
            [("id", notifiable.NotifiableKey), ("hash", EmailVerification.Hash(email))]);
    }

    /// <summary>The services of the send in progress.</summary>
    protected IServiceProvider Services => NotificationScope.Current?.Services
        ?? throw new InvalidOperationException("VerifyEmail builds its link while it is being sent: send it through INotificationDispatcher.");
}

/// <summary>The <see cref="IAuthNotificationSender"/> of <c>AddNotifications</c>: <c>notify(new ResetPassword($token))</c> and <c>notify(new VerifyEmail)</c>.</summary>
public sealed class NotificationAuthSender(IServiceProvider services) : IAuthNotificationSender
{
    public async ValueTask SendPasswordResetAsync(ICanResetPassword user, string token, CancellationToken ct = default)
        => await services.GetRequiredService<INotificationDispatcher>().SendAsync(Notifiable(user), new ResetPassword(token), ct).ConfigureAwait(false);

    public async ValueTask SendEmailVerificationAsync(IMustVerifyEmail user, CancellationToken ct = default)
        => await services.GetRequiredService<INotificationDispatcher>().SendAsync(Notifiable(user), new VerifyEmail(), ct).ConfigureAwait(false);

    private static INotifiable Notifiable(object user) => user as INotifiable
        ?? throw new InvalidOperationException($"{user.GetType().Name} must implement INotifiable (Laravel's Notifiable trait) to be sent the authentication mails.");
}

internal static class AuthMailUrls
{
    /// <summary>The registered signer, rooted at <c>APP_URL</c> when it has no root of its own.</summary>
    public static UrlSigner Signer(IServiceProvider services)
    {
        var signer = services.GetService<UrlSigner>()
            ?? throw new InvalidOperationException("The authentication mails build their links with LaraNet's URL signer: call services.AddSignedUrls(...).");
        return signer.Root is { Length: > 0 } ? signer : signer.WithRoot(services.GetService<MailOptions>()?.AppUrl ?? "http://localhost");
    }
}
