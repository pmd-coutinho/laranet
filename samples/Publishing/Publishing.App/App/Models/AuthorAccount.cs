using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using LaraNet.Mail;
using LaraNet.Notifications;
using Publishing.Data;

namespace Publishing.App.App.Models;

/// <summary>
/// M17 phase 2: an author as a Laravel <c>User</c> model, with a database: <c>Authenticatable</c> (through its
/// provider, <see cref="Services.AuthorAccounts"/>), <c>CanResetPassword</c>, <c>MustVerifyEmail</c> and
/// <c>Notifiable</c>. The account columns live here, not on <see cref="AuthenticatedAuthor"/>, so the pages and the
/// Inertia props that read the author never see the password hash or the remember token.
/// </summary>
public sealed record AuthorAccount(int Id, string Name, string Email)
    : AuthenticatedAuthor(Id, Name, Email), ICanResetPassword, IMustVerifyEmail, INotifiable, IMailRecipient
{
    /// <summary>The <c>password</c> column: a bcrypt hash. Never printed or serialized (Laravel's <c>$hidden</c>).</summary>
    [JsonIgnore]
    public string? PasswordHash { get; set; }

    /// <summary>The <c>remember_token</c> column. Never printed or serialized (Laravel's <c>$hidden</c>).</summary>
    [JsonIgnore]
    public string? RememberToken { get; set; }

    /// <summary>The <c>email_verified_at</c> column.</summary>
    public DateTimeOffset? EmailVerifiedAt { get; set; }

    /// <summary>A new name or email from the profile form (Eloquent's dirty attributes before <c>save()</c>).</summary>
    public string NewName { get; set; } = Name;

    /// <inheritdoc cref="NewName"/>
    public string NewEmail { get; set; } = Email;

    public string GetEmailForPasswordReset() => Email;

    /// <summary>
    /// <c>sendPasswordResetNotification($token)</c>, overridden as a Laravel app may: the <c>ResetPassword</c> mail goes
    /// out after the response (<see cref="Jobs.SendAccountMail"/>), so the time of the forgot-password answer does not
    /// show whether a link was sent. <c>request.Bus()</c> must have been called in the request (the account flows do).
    /// </summary>
    public ValueTask SendPasswordResetNotificationAsync(string token, IServiceProvider services, CancellationToken ct = default)
        => services.GetRequiredService<IBus>().DispatchAfterResponseAsync(Jobs.SendAccountMail.To(this, new ResetPassword(token)), ct);

    public string GetEmailForVerification() => Email;

    /// <summary><c>hasVerifiedEmail()</c>.</summary>
    public bool HasVerifiedEmail() => EmailVerifiedAt is not null;

    /// <summary>The <c>notifiable_type</c> of the M18 notifications table, as for <see cref="Notifications.Author"/>.</summary>
    public string NotifiableType => "Publishing.Data.AuthorEntity";

    public string? NotifiableKey => Id.ToString(CultureInfo.InvariantCulture);

    string? IMailRecipient.Name => Name;

    /// <summary>
    /// The record's <c>ToString()</c> without the password hash and the remember token, so a log line or an exception
    /// message that prints the user shows neither (the synthesized one prints every public property).
    /// </summary>
    protected override bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Id = ").Append(Id.ToString(CultureInfo.InvariantCulture))
            .Append(", Name = ").Append(Name)
            .Append(", Email = ").Append(Email)
            .Append(", EmailVerifiedAt = ").Append(EmailVerifiedAt?.ToString("O", CultureInfo.InvariantCulture));
        return true;
    }
}
