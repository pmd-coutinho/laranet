using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Encryption;

namespace LaraNet.Core.Auth.TwoFactor;

/// <summary>Configuration options for Fortify-compatible two-factor authentication.</summary>
public sealed class TwoFactorOptions
{
    /// <summary>Whether two-factor authentication feature is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Whether users must confirm 2FA setup with a live TOTP code before it activates on login.</summary>
    public bool Confirm { get; set; } = true;

    /// <summary>Whether managing 2FA and viewing security settings requires recent password confirmation.</summary>
    public bool ConfirmPassword { get; set; } = true;

    /// <summary>Allowed clock skew in 30-second steps on each side of the current time. Default 1 (±30s).</summary>
    public int Window { get; set; } = 1;

    /// <summary>Issuer label shown in authenticator apps.</summary>
    public string Issuer { get; set; } = "LaraNet";
}

/// <summary>
/// Fortify-compatible two-factor authentication provider: generates 160-bit Base32 secrets, builds
/// <c>otpauth://totp/...</c> URLs, renders inline SVG QR codes, encrypts/decrypts secrets and recovery codes
/// at rest via <see cref="Encrypter"/>, and verifies TOTP codes with cache-backed replay protection.
/// </summary>
public sealed class TwoFactorAuthenticationProvider
{
    private readonly TwoFactorOptions _options;
    private readonly Encrypter _encrypter;
    private readonly AppKey _appKey;
    private readonly CacheRepository? _cache;
    private readonly TimeProvider _time;

    public TwoFactorAuthenticationProvider(
        TwoFactorOptions options,
        Encrypter encrypter,
        AppKey appKey,
        CacheManager? cacheManager = null,
        TimeProvider? time = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _encrypter = encrypter ?? throw new ArgumentNullException(nameof(encrypter));
        _appKey = appKey ?? throw new ArgumentNullException(nameof(appKey));
        _cache = cacheManager?.Store();
        _time = time ?? TimeProvider.System;
    }

    public TwoFactorOptions Options => _options;

    /// <summary>Generates a new 160-bit Base32 TOTP secret.</summary>
    public string GenerateSecretKey() => Totp.GenerateSecret(Totp.DefaultSecretBytes);

    /// <summary>Encrypts a plaintext TOTP secret for database storage.</summary>
    public string EncryptSecret(string plainSecret) => _encrypter.EncryptString(plainSecret);

    /// <summary>Decrypts a stored TOTP secret.</summary>
    public string DecryptSecret(string encryptedSecret) => _encrypter.DecryptString(encryptedSecret);

    /// <summary>Generates 8 random single-use recovery codes.</summary>
    public string[] GenerateRecoveryCodes() => RecoveryCodes.Generate(RecoveryCodes.DefaultCount);

    /// <summary>Encrypts recovery codes as a JSON array payload for database storage.</summary>
    public string EncryptRecoveryCodes(string[] codes) => RecoveryCodes.Encrypt(_encrypter, codes);

    /// <summary>Decrypts stored recovery codes back to a string array.</summary>
    public string[] DecryptRecoveryCodes(string encryptedCodes) => RecoveryCodes.Decrypt(_encrypter, encryptedCodes);

    /// <summary>Builds a standard <c>otpauth://totp/...</c> provisioning URI.</summary>
    public string QrCodeUrl(string accountEmail, string plainSecret, string? issuer = null)
    {
        var iss = string.IsNullOrWhiteSpace(issuer) ? _options.Issuer : issuer;
        var label = Uri.EscapeDataString($"{iss}:{accountEmail}");
        var escapedIssuer = Uri.EscapeDataString(iss);
        return $"otpauth://totp/{label}?secret={Uri.EscapeDataString(plainSecret)}&issuer={escapedIssuer}&algorithm=SHA1&digits=6&period=30";
    }

    /// <summary>Renders an inline SVG QR code for the given <c>otpauth://</c> URL.</summary>
    public string RenderQrCodeSvg(string otpauthUrl, int size = 192) => QrCodeSvg.Render(otpauthUrl, size);

    /// <summary>
    /// Verifies a TOTP code against a plaintext Base32 secret using the configured skew window and rejects
    /// replayed codes (any time step less than or equal to the last accepted step for this secret).
    /// </summary>
    public async ValueTask<bool> VerifyAsync(string plainSecret, string? code, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        if (!Totp.Verify(plainSecret, code, now, out var matchedStep, _options.Window))
            return false;

        if (_cache is null)
            return true;

        var cacheKey = ReplayCacheKey(plainSecret);
        var lastStep = await _cache.GetAsync<long?>(cacheKey, ct).ConfigureAwait(false);
        if (lastStep is { } previous && matchedStep <= previous)
            return false;

        var ttlSeconds = (_options.Window * 2 + 1) * Totp.DefaultPeriodSeconds;
        await _cache.PutAsync(cacheKey, matchedStep, Ttl.FromSeconds(ttlSeconds), ct).ConfigureAwait(false);
        return true;
    }

    private string ReplayCacheKey(string plainSecret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(_appKey.Current);
        var secretBytes = Encoding.UTF8.GetBytes(plainSecret);
        var mac = HMACSHA256.HashData(keyBytes, secretBytes);
        return "fortify.2fa_timestep." + Convert.ToHexStringLower(mac);
    }
}
