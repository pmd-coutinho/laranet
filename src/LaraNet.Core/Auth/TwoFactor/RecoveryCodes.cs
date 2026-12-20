using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Encryption;

namespace LaraNet.Core.Auth.TwoFactor;

[JsonSerializable(typeof(string[]))]
internal sealed partial class RecoveryCodesJsonContext : JsonSerializerContext;

/// <summary>
/// Fortify-compatible single-use recovery codes (<c>xxxxxxxxxx-xxxxxxxxxx</c>): generated with
/// <see cref="RandomNumberGenerator"/>, encrypted at rest with <see cref="Encrypter"/>, verified across all entries
/// in constant time, and replaced upon use.
/// </summary>
public static class RecoveryCodes
{
    public const int DefaultCount = 8;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>Generates <paramref name="count"/> random recovery codes in Fortify's <c>10-10</c> format.</summary>
    public static string[] Generate(int count = DefaultCount)
    {
        if (count <= 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        var codes = new string[count];
        for (var i = 0; i < count; i++)
            codes[i] = GenerateOne();
        return codes;
    }

    /// <summary>Generates a single random recovery code (<c>xxxxxxxxxx-xxxxxxxxxx</c>).</summary>
    public static string GenerateOne()
        => $"{RandomAlphanumeric(10)}-{RandomAlphanumeric(10)}";

    /// <summary>Encrypts recovery codes as a JSON array string using <paramref name="encrypter"/>.</summary>
    public static string Encrypt(Encrypter encrypter, string[] codes)
    {
        ArgumentNullException.ThrowIfNull(encrypter);
        ArgumentNullException.ThrowIfNull(codes);
        var json = JsonSerializer.Serialize(codes, RecoveryCodesJsonContext.Default.StringArray);
        return encrypter.EncryptString(json);
    }

    /// <summary>Decrypts an encrypted recovery-codes payload back to a string array.</summary>
    public static string[] Decrypt(Encrypter encrypter, string encryptedPayload)
    {
        ArgumentNullException.ThrowIfNull(encrypter);
        ArgumentException.ThrowIfNullOrEmpty(encryptedPayload);
        var json = encrypter.DecryptString(encryptedPayload);
        return JsonSerializer.Deserialize(json, RecoveryCodesJsonContext.Default.StringArray) ?? [];
    }

    /// <summary>
    /// Checks <paramref name="submittedCode"/> against every stored code in constant time (no short-circuit).
    /// On match, replaces the consumed code with a fresh random code, returns the updated array in
    /// <paramref name="updatedCodes"/>, and outputs the consumed code in <paramref name="matchedCode"/>.
    /// </summary>
    public static bool TryConsumeAndReplace(
        string[] storedCodes,
        string? submittedCode,
        out string[] updatedCodes,
        out string? matchedCode)
    {
        updatedCodes = storedCodes;
        matchedCode = null;
        if (storedCodes.Length == 0 || string.IsNullOrWhiteSpace(submittedCode))
            return false;

        var candidate = Encoding.UTF8.GetBytes(submittedCode.Trim());
        var matchedIndex = -1;

        for (var i = 0; i < storedCodes.Length; i++)
        {
            var entry = Encoding.UTF8.GetBytes(storedCodes[i]);
            if (CryptographicOperations.FixedTimeEquals(candidate, entry))
                matchedIndex = i;
        }

        if (matchedIndex < 0)
            return false;

        updatedCodes = (string[])storedCodes.Clone();
        matchedCode = updatedCodes[matchedIndex];
        updatedCodes[matchedIndex] = GenerateOne();
        return true;
    }

    private static string RandomAlphanumeric(int length)
    {
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }
}
