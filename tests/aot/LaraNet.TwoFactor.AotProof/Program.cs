using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

var key = "base64:" + Convert.ToBase64String(Enumerable.Range(1, 32).Select(static i => (byte)i).ToArray());
var services = new ServiceCollection();
services.AddAppKey(key);
services.AddCache(static c => c.AddArray("array"));
services.AddTwoFactorAuthentication(static o => o.Issuer = "LaraNet AOT");

await using var provider = services.BuildServiceProvider();
var twoFactor = provider.GetRequiredService<TwoFactorAuthenticationProvider>();

var secret = twoFactor.GenerateSecretKey();
var encryptedSecret = twoFactor.EncryptSecret(secret);
var decryptedSecret = twoFactor.DecryptSecret(encryptedSecret);
if (secret != decryptedSecret)
    throw new InvalidOperationException("2FA secret round-trip failed.");

var url = twoFactor.QrCodeUrl("alice@example.com", secret);
var svg = twoFactor.RenderQrCodeSvg(url);
if (!svg.StartsWith("<svg ", StringComparison.Ordinal) || !svg.EndsWith("</svg>", StringComparison.Ordinal))
    throw new InvalidOperationException("QR SVG generation failed.");

var code = Totp.ComputeCode(secret, DateTimeOffset.UtcNow);
if (!await twoFactor.VerifyAsync(secret, code))
    throw new InvalidOperationException("Valid TOTP failed verification.");
if (await twoFactor.VerifyAsync(secret, code))
    throw new InvalidOperationException("Replayed TOTP was not rejected.");

var recovery = twoFactor.GenerateRecoveryCodes();
var encryptedRecovery = twoFactor.EncryptRecoveryCodes(recovery);
var decryptedRecovery = twoFactor.DecryptRecoveryCodes(encryptedRecovery);
if (!RecoveryCodes.TryConsumeAndReplace(decryptedRecovery, recovery[0], out var updated, out _))
    throw new InvalidOperationException("Recovery code consumption failed.");
if (RecoveryCodes.TryConsumeAndReplace(updated, recovery[0], out _, out _))
    throw new InvalidOperationException("Consumed recovery code was reused.");

Console.WriteLine($"TwoFactor AOT OK (secret={secret.Length} chars, svg={svg.Length} bytes)");
