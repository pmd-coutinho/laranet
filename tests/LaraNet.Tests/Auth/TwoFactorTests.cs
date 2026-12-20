using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Auth.TwoFactor;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

public sealed class TwoFactorTests
{
    // RFC 6238 Appendix B test vectors (SHA-1, 8 digits, period 30s, seed "12345678901234567890")
    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Totp_Matches_Rfc6238_AppendixB_Sha1_Vectors(long unixSeconds, string expectedCode)
    {
        var seed = Encoding.ASCII.GetBytes("12345678901234567890");
        var step = unixSeconds / 30L;
        var actual = Totp.ComputeCodeForStep(seed, step, digits: 8, HashAlgorithmName.SHA1);
        Assert.Equal(expectedCode, actual);
    }

    [Fact]
    public void Base32_RoundTrips_Random_160Bit_Secret()
    {
        var secret = Totp.GenerateSecret(20);
        Assert.Equal(32, secret.Length); // 20 bytes * 8 / 5 = 32 Base32 chars
        var decoded = Totp.Base32Decode(secret);
        Assert.Equal(20, decoded.Length);
        Assert.Equal(secret, Totp.Base32Encode(decoded));
    }

    [Fact]
    public void Totp_Verify_Honours_ClockSkew_At_Both_Ends_Of_Window()
    {
        var secret = Totp.Base32Encode(Encoding.ASCII.GetBytes("12345678901234567890"));
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 15, TimeSpan.Zero);

        var prev2 = Totp.ComputeCode(secret, now.AddSeconds(-60));
        var prev1 = Totp.ComputeCode(secret, now.AddSeconds(-30));
        var curr = Totp.ComputeCode(secret, now);
        var next1 = Totp.ComputeCode(secret, now.AddSeconds(30));
        var next2 = Totp.ComputeCode(secret, now.AddSeconds(60));

        Assert.False(Totp.Verify(secret, prev2, now, out _, window: 1));
        Assert.True(Totp.Verify(secret, prev1, now, out var s1, window: 1));
        Assert.True(Totp.Verify(secret, curr, now, out var s0, window: 1));
        Assert.True(Totp.Verify(secret, next1, now, out var sn1, window: 1));
        Assert.False(Totp.Verify(secret, next2, now, out _, window: 1));

        Assert.Equal(s0 - 1, s1);
        Assert.Equal(s0 + 1, sn1);
    }

    [Fact]
    public async Task Provider_Rejects_Replayed_Totp_And_Encrypts_Secrets_At_Rest()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var key = "base64:" + Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

        var sc = new ServiceCollection();
        sc.AddSingleton<TimeProvider>(clock);
        sc.AddAppKey(key);
        sc.AddCache(c => c.AddArray("array"));
        sc.AddTwoFactorAuthentication(o => o.Issuer = "LaraNet Test");
        await using var sp = sc.BuildServiceProvider();

        var provider = sp.GetRequiredService<TwoFactorAuthenticationProvider>();
        var secret = provider.GenerateSecretKey();
        var encrypted = provider.EncryptSecret(secret);
        Assert.NotEqual(secret, encrypted);
        Assert.DoesNotContain(secret, encrypted, StringComparison.Ordinal);
        Assert.Equal(secret, provider.DecryptSecret(encrypted));

        var code = Totp.ComputeCode(secret, clock.GetUtcNow());
        Assert.True(await provider.VerifyAsync(secret, code));
        // Same code replayed in same step -> rejected
        Assert.False(await provider.VerifyAsync(secret, code));

        // Previous step (<= last accepted step) -> rejected
        var prevCode = Totp.ComputeCode(secret, clock.GetUtcNow().AddSeconds(-30));
        Assert.False(await provider.VerifyAsync(secret, prevCode));

        // Advance one step -> new code accepted
        clock.Advance(TimeSpan.FromSeconds(30));
        var nextCode = Totp.ComputeCode(secret, clock.GetUtcNow());
        Assert.True(await provider.VerifyAsync(secret, nextCode));
    }

    [Fact]
    public void RecoveryCodes_Encrypt_Consume_SingleUse_And_Replace()
    {
        var rawKey = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();
        var encrypter = new Encrypter(rawKey, "aes-256-cbc");
        var codes = RecoveryCodes.Generate();

        Assert.Equal(8, codes.Length);
        Assert.All(codes, c =>
        {
            Assert.Equal(21, c.Length);
            Assert.Equal('-', c[10]);
        });

        var encrypted = RecoveryCodes.Encrypt(encrypter, codes);
        Assert.DoesNotContain(codes[0], encrypted, StringComparison.Ordinal);
        var decrypted = RecoveryCodes.Decrypt(encrypter, encrypted);
        Assert.Equal(codes, decrypted);

        var target = decrypted[3];
        Assert.True(RecoveryCodes.TryConsumeAndReplace(decrypted, target, out var updated, out var matched));
        Assert.Equal(target, matched);
        Assert.NotEqual(target, updated[3]);
        Assert.Equal(8, updated.Length);

        // Consumed code cannot be reused
        Assert.False(RecoveryCodes.TryConsumeAndReplace(updated, target, out _, out _));
        Assert.False(RecoveryCodes.TryConsumeAndReplace(updated, "invalid-code", out _, out _));
    }

    [Theory]
    [InlineData("otpauth://totp/App:a@b.co?secret=JBSWY3DPEHPK3PXP&issuer=App")]
    [InlineData("otpauth://totp/LaraNet:alice%40example.com?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=LaraNet&algorithm=SHA1&digits=6&period=30")]
    [InlineData("otpauth://totp/LaraNet%20Starter%20Kit:very.long.developer.address%40engineering.example.org?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=LaraNet%20Starter%20Kit&algorithm=SHA1&digits=6&period=30")]
    public void QrCodeSvg_Renders_Valid_Inline_Svg_For_Different_Url_Lengths(string otpauthUrl)
    {
        var svg = QrCodeSvg.Render(otpauthUrl);
        Assert.StartsWith("<svg ", svg, StringComparison.Ordinal);
        Assert.EndsWith("</svg>", svg, StringComparison.Ordinal);
        Assert.Contains("<path fill=\"#000000\" d=\"M", svg, StringComparison.Ordinal);
        Assert.Contains("viewBox=\"0 0 ", svg, StringComparison.Ordinal);
    }

    [Fact]
    public void QrCodeSvg_Emits_Utf8_Eci_Header_For_Non_Ascii_Payloads()
    {
        var ascii14 = QrCodeSvg.EncodeMatrix(new string('a', 14));
        Assert.Equal(21, ascii14.GetLength(0)); // Version 1-M holds 14 ASCII bytes

        // 13 UTF-8 bytes with non-ASCII requires the 12-bit UTF-8 ECI header (24 header bits + 104 data bits = 128 -> V1),
        // while 14 UTF-8 bytes with non-ASCII overflows V1 (136 bits > 128) and bumps to V2 (25x25).
        var utf8V1 = QrCodeSvg.EncodeMatrix("aaaaaaaaaaaé"); // 11 + 2 = 13 UTF-8 bytes
        Assert.Equal(21, utf8V1.GetLength(0));

        var utf8V2 = QrCodeSvg.EncodeMatrix("aaaaaaaaaaaaé"); // 12 + 2 = 14 UTF-8 bytes
        Assert.Equal(25, utf8V2.GetLength(0));

        var svg = QrCodeSvg.Render("otpauth://totp/Caf%C3%A9:josé@example.com?secret=JBSWY3DPEHPK3PXP");
        Assert.StartsWith("<svg ", svg, StringComparison.Ordinal);
        Assert.EndsWith("</svg>", svg, StringComparison.Ordinal);
    }
}
