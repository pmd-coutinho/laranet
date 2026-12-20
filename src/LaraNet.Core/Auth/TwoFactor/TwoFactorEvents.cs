namespace LaraNet.Core.Auth.TwoFactor;

/// <summary>Dispatched when two-factor authentication is enabled on a user (before confirmation).</summary>
public sealed record TwoFactorAuthenticationEnabled(ITwoFactorAuthenticatable User);

/// <summary>Dispatched when a user confirms two-factor authentication setup with a valid TOTP code.</summary>
public sealed record TwoFactorAuthenticationConfirmed(ITwoFactorAuthenticatable User);

/// <summary>Dispatched when two-factor authentication is disabled on a user.</summary>
public sealed record TwoFactorAuthenticationDisabled(ITwoFactorAuthenticatable User);

/// <summary>Dispatched when a valid TOTP code is provided during the login challenge.</summary>
public sealed record ValidTwoFactorAuthenticationCodeProvided(ITwoFactorAuthenticatable User);

/// <summary>Dispatched when a two-factor challenge fails.</summary>
public sealed record TwoFactorAuthenticationFailed(ITwoFactorAuthenticatable User);

/// <summary>Dispatched when a single-use recovery code is consumed and replaced.</summary>
public sealed record RecoveryCodeReplaced(ITwoFactorAuthenticatable User, string ReplacedCode);
