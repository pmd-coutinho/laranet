namespace LaraNet.Core.Auth.TwoFactor;

/// <summary>
/// Contract for a user model that supports Fortify-style TOTP two-factor authentication.
/// <see cref="TwoFactorSecret"/> and <see cref="TwoFactorRecoveryCodes"/> store encrypted payloads (never plaintext).
/// </summary>
public interface ITwoFactorAuthenticatable
{
    /// <summary>Encrypted Base32 TOTP secret, or null when 2FA is not enabled.</summary>
    string? TwoFactorSecret { get; set; }

    /// <summary>Encrypted JSON array of single-use recovery codes, or null when 2FA is not enabled.</summary>
    string? TwoFactorRecoveryCodes { get; set; }

    /// <summary>UTC timestamp when the user confirmed 2FA setup with a live TOTP code, or null if pending/disabled.</summary>
    DateTimeOffset? TwoFactorConfirmedAt { get; set; }

    /// <summary>Account label (typically email) embedded in the <c>otpauth://</c> provisioning URI.</summary>
    string GetTwoFactorEmail();

    /// <summary>True when 2FA has been enabled and (if confirmation is required) confirmed.</summary>
    bool HasEnabledTwoFactorAuthentication(bool requiresConfirmation = true)
        => !string.IsNullOrEmpty(TwoFactorSecret) && (!requiresConfirmation || TwoFactorConfirmedAt is not null);
}
