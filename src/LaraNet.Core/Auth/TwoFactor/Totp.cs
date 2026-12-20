using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Core.Auth.TwoFactor;

/// <summary>
/// RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30-second step) and RFC 4648 Base32 helpers.
/// Secrets default to 160 bits (20 random bytes, 32 Base32 characters) per RFC 4226 §4 / RFC 6238.
/// </summary>
public static class Totp
{
    public const int DefaultDigits = 6;
    public const int DefaultPeriodSeconds = 30;
    public const int DefaultSecretBytes = 20; // 160-bit secret

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Generates a cryptographically random Base32-encoded secret (default 160-bit / 32 chars).</summary>
    public static string GenerateSecret(int byteLength = DefaultSecretBytes)
    {
        if (byteLength < 10)
            throw new ArgumentOutOfRangeException(nameof(byteLength), "TOTP secret must be at least 80 bits (10 bytes); 20 bytes (160 bits) is recommended.");
        Span<byte> buffer = byteLength <= 64 ? stackalloc byte[byteLength] : new byte[byteLength];
        RandomNumberGenerator.Fill(buffer);
        return Base32Encode(buffer);
    }

    /// <summary>Computes the TOTP code for a given Base32 secret and UTC timestamp.</summary>
    public static string ComputeCode(string base32Secret, DateTimeOffset timestamp, int digits = DefaultDigits, int periodSeconds = DefaultPeriodSeconds)
    {
        var key = Base32Decode(base32Secret);
        var timeStep = timestamp.ToUnixTimeSeconds() / periodSeconds;
        return ComputeCodeForStep(key, timeStep, digits);
    }

    /// <summary>Computes the TOTP code for a raw key and integer time step (RFC 6238 Appendix B helper).</summary>
    public static string ComputeCodeForStep(ReadOnlySpan<byte> key, long timeStep, int digits = DefaultDigits, HashAlgorithmName? algorithm = null)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);

        var alg = algorithm ?? HashAlgorithmName.SHA1;
        Span<byte> hash = stackalloc byte[64];
        int hashLen;
        if (alg == HashAlgorithmName.SHA1)
            hashLen = HMACSHA1.HashData(key, counter, hash);
        else if (alg == HashAlgorithmName.SHA256)
            hashLen = HMACSHA256.HashData(key, counter, hash);
        else if (alg == HashAlgorithmName.SHA512)
            hashLen = HMACSHA512.HashData(key, counter, hash);
        else
            throw new NotSupportedException($"Unsupported TOTP hash algorithm: {alg.Name}");

        var offset = hash[hashLen - 1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
                     | ((hash[offset + 1] & 0xFF) << 16)
                     | ((hash[offset + 2] & 0xFF) << 8)
                     | (hash[offset + 3] & 0xFF);

        var mod = 1;
        for (var i = 0; i < digits; i++)
            mod *= 10;

        var otp = binary % mod;
        return otp.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>
    /// Verifies a user-submitted TOTP code within <c>±window</c> time steps using constant-time comparisons
    /// across the entire window. Returns true and the matched <paramref name="matchedTimeStep"/> when valid.
    /// </summary>
    public static bool Verify(
        string base32Secret,
        string? code,
        DateTimeOffset timestamp,
        out long matchedTimeStep,
        int window = 1,
        int digits = DefaultDigits,
        int periodSeconds = DefaultPeriodSeconds)
    {
        matchedTimeStep = 0;
        if (string.IsNullOrEmpty(code) || string.IsNullOrWhiteSpace(base32Secret))
            return false;

        var normalized = code.Trim().Replace(" ", "", StringComparison.Ordinal);
        if (normalized.Length != digits)
            return false;
        foreach (var ch in normalized)
        {
            if (!char.IsAsciiDigit(ch))
                return false;
        }

        byte[] key;
        try
        {
            key = Base32Decode(base32Secret);
        }
        catch (FormatException)
        {
            return false;
        }

        if (key.Length == 0)
            return false;

        var currentStep = timestamp.ToUnixTimeSeconds() / periodSeconds;
        var submittedBytes = Encoding.ASCII.GetBytes(normalized);
        var matched = false;
        long foundStep = 0;

        // Scan every step in the window without early return to avoid timing side channels.
        for (var offset = -window; offset <= window; offset++)
        {
            var step = currentStep + offset;
            if (step < 0)
                continue;
            var expected = ComputeCodeForStep(key, step, digits);
            var expectedBytes = Encoding.ASCII.GetBytes(expected);
            if (CryptographicOperations.FixedTimeEquals(submittedBytes, expectedBytes))
            {
                matched = true;
                foundStep = step;
            }
        }

        matchedTimeStep = foundStep;
        return matched;
    }

    /// <summary>RFC 4648 Base32 encoding without padding (standard for <c>otpauth://</c> secrets).</summary>
    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return string.Empty;

        var outputLength = (data.Length * 8 + 4) / 5;
        var chars = new char[outputLength];
        var index = 0;

        uint acc = 0;
        var accBits = 0;
        for (var i = 0; i < data.Length; i++)
        {
            acc = (acc << 8) | data[i];
            accBits += 8;
            while (accBits >= 5)
            {
                accBits -= 5;
                chars[index++] = Base32Alphabet[(int)((acc >> accBits) & 0x1F)];
            }
        }
        if (accBits > 0)
            chars[index++] = Base32Alphabet[(int)((acc << (5 - accBits)) & 0x1F)];

        return new string(chars, 0, index);
    }

    /// <summary>RFC 4648 Base32 decoding (case-insensitive, ignores spaces, dashes, and <c>=</c> padding).</summary>
    public static byte[] Base32Decode(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length == 0)
            return [];

        var output = new List<byte>((input.Length * 5) / 8);
        uint acc = 0;
        var accBits = 0;

        foreach (var raw in input)
        {
            if (raw is ' ' or '-' or '=')
                continue;
            var ch = char.ToUpperInvariant(raw);
            var val = Base32Alphabet.IndexOf(ch);
            if (val < 0)
                throw new FormatException($"Invalid Base32 character: '{raw}'.");

            acc = (acc << 5) | (uint)val;
            accBits += 5;
            if (accBits >= 8)
            {
                accBits -= 8;
                output.Add((byte)((acc >> accBits) & 0xFF));
            }
        }

        return output.ToArray();
    }
}
