using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Mail;
using LaraNet.Notifications;

namespace LaraNetVue.App.Models;

/// <summary>
/// Mirrors Laravel 12's <c>App\Models\User</c> with <c>MustVerifyEmail</c>, <c>CanResetPassword</c>,
/// <c>Notifiable</c>, and <c>TwoFactorAuthenticatable</c>. Sensitive fields are hidden from JSON and <c>ToString()</c>.
/// </summary>
[Authenticatable]
public sealed partial class User : IMustVerifyEmail, ICanResetPassword, ITwoFactorAuthenticatable, INotifiable, IMailRecipient
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public DateTimeOffset? EmailVerifiedAt { get; set; }

    [JsonIgnore]
    public string Password { get; set; } = string.Empty;

    [JsonIgnore]
    public string? RememberToken { get; set; }

    [JsonIgnore]
    public string? TwoFactorSecret { get; set; }

    [JsonIgnore]
    public string? TwoFactorRecoveryCodes { get; set; }

    public DateTimeOffset? TwoFactorConfirmedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string GetEmailForVerification() => Email;
    public string GetEmailForPasswordReset() => Email;
    public string GetTwoFactorEmail() => Email;
    public bool HasVerifiedEmail() => EmailVerifiedAt is not null;
    public string NotifiableKey => Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public object? RouteNotificationFor(string channel, Notification notification) => channel switch
    {
        NotificationChannels.Mail => Email,
        NotificationChannels.Database => this,
        _ => null,
    };

    public override string ToString() => $"User {{ Id = {Id}, Email = {Email} }}";
}
