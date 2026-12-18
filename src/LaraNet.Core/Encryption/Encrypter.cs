using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LaraNet.Core.Encryption;

/// <summary>
/// Laravel's <c>Illuminate\Encryption\Encrypter</c> (the <c>Crypt</c> facade): AES-128/256-CBC with an HMAC-SHA256, or
/// AES-128/256-GCM, in Laravel's payload format, so a value encrypted by a Laravel application with the same
/// <c>APP_KEY</c> decrypts here and the reverse. Register it with <c>services.AddEncryption()</c> and inject it.
/// </summary>
/// <remarks>
/// A CBC payload's MAC is checked with every key, in constant time, before anything is decrypted, and only a key whose
/// MAC matched ever decrypts; so there is no padding oracle and no timing that tells which key matched. A serialized
/// payload is read with <see cref="PhpSerializer"/>'s safe subset: no PHP or .NET object is ever built from it.
/// </remarks>
public sealed class Encrypter
{
    private static readonly string[] SupportedCipherNames = ["aes-128-cbc", "aes-256-cbc", "aes-128-gcm", "aes-256-gcm"];

    private readonly byte[] _key;
    private byte[][] _previousKeys = [];

    /// <summary>
    /// Laravel's <c>new Encrypter($key, $cipher)</c>. <paramref name="key"/> is the raw key: 16 bytes for the AES-128
    /// ciphers, 32 for AES-256. Throws <see cref="ArgumentException"/> with Laravel's message otherwise.
    /// </summary>
    public Encrypter(byte[] key, string cipher = "aes-128-cbc")
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(cipher);
        if (!Supported(key, cipher))
            throw UnsupportedCipher();
        _key = (byte[])key.Clone();
        Cipher = cipher;
        var lower = cipher.ToLowerInvariant();
        IsAead = lower.EndsWith("-gcm", StringComparison.Ordinal);
        IvLength = IsAead ? 12 : 16;
    }

    /// <summary>The cipher, as given (<c>AES-256-CBC</c>, <c>aes-256-gcm</c>, ...).</summary>
    public string Cipher { get; }

    private bool IsAead { get; }

    private int IvLength { get; }

    /// <summary>
    /// Laravel's <c>EncryptionServiceProvider</c>: an encrypter for <c>APP_KEY</c> and <c>APP_PREVIOUS_KEYS</c>. Each key
    /// must start with <c>base64:</c> (stricter than Laravel, which also takes the raw bytes of a key without it).
    /// </summary>
    public static Encrypter FromAppKey(string key, IEnumerable<string>? previousKeys = null, string cipher = "AES-256-CBC")
    {
        var encrypter = new Encrypter(ParseKey(key, "APP_KEY"), cipher);
        if (previousKeys is not null)
            encrypter.PreviousKeys(previousKeys.Select(static k => ParseKey(k, "APP_PREVIOUS_KEYS")));
        return encrypter;
    }

    /// <summary>The raw bytes of a <c>base64:</c> key. Throws <see cref="ArgumentException"/> for any other form.</summary>
    public static byte[] ParseKey(string key, string name = "APP_KEY")
    {
        ArgumentNullException.ThrowIfNull(key);
        const string prefix = "base64:";
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
            throw new ArgumentException(
                $"{name} must start with \"base64:\" followed by the base64 of the key bytes, as php artisan key:generate and AppKey.Generate() write it.", nameof(key));
        try
        {
            return Convert.FromBase64String(key[prefix.Length..]);
        }
        catch (FormatException)
        {
            throw new ArgumentException($"{name} is not valid base64 after \"base64:\".", nameof(key));
        }
    }

    /// <summary>Laravel's <c>Encrypter::supported</c>: a known cipher (case ignored) and a key of its length.</summary>
    public static bool Supported(ReadOnlySpan<byte> key, string cipher)
        => KeySize(cipher) is { } size && key.Length == size;

    /// <summary>Laravel's <c>Encrypter::generateKey</c>: random bytes of the cipher's key length (32 for an unknown cipher).</summary>
    public static byte[] GenerateKey(string cipher) => RandomNumberGenerator.GetBytes(KeySize(cipher) ?? 32);

    private static int? KeySize(string? cipher) => cipher?.ToLowerInvariant() switch
    {
        "aes-128-cbc" or "aes-128-gcm" => 16,
        "aes-256-cbc" or "aes-256-gcm" => 32,
        _ => null,
    };

    private static ArgumentException UnsupportedCipher()
        => new($"Unsupported cipher or incorrect key length. Supported ciphers are: {string.Join(", ", SupportedCipherNames)}.");

    /// <summary>Laravel's <c>getKey</c>: a copy of the current key.</summary>
    public byte[] GetKey() => (byte[])_key.Clone();

    /// <summary>Laravel's <c>getAllKeys</c>: the current key, then the previous ones (copies).</summary>
    public IReadOnlyList<byte[]> GetAllKeys() => [GetKey(), .. GetPreviousKeys()];

    /// <summary>Laravel's <c>getPreviousKeys</c> (copies).</summary>
    public IReadOnlyList<byte[]> GetPreviousKeys() => _previousKeys.Select(static k => (byte[])k.Clone()).ToArray();

    /// <summary>
    /// Laravel's <c>previousKeys</c>: keys that still decrypt, tried after the current one. Each must suit the cipher.
    /// Set it before the encrypter is shared.
    /// </summary>
    public Encrypter PreviousKeys(IEnumerable<byte[]> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var list = keys.Select(static k => (byte[])k.Clone()).ToArray();
        foreach (var key in list)
        {
            if (!Supported(key, Cipher))
                throw UnsupportedCipher();
        }
        _previousKeys = list;
        return this;
    }

    // ---------------------------------------------------------------- encrypting

    /// <summary>
    /// Laravel's <c>encrypt($value, $serialize)</c>. With <paramref name="serialize"/> (the default) the value is written
    /// with PHP's <c>serialize</c> (<see cref="PhpSerializer"/>'s subset), so Laravel's <c>decrypt</c> reads it back as
    /// the same PHP value. Without it, <paramref name="value"/> must be a string (or bytes).
    /// </summary>
    public string Encrypt(object? value, bool serialize = true)
    {
        if (serialize)
            return EncryptBytes(PhpSerializer.Serialize(value));
        return value switch
        {
            string text => EncryptString(text),
            byte[] bytes => EncryptBytes(bytes),
            _ => throw new ArgumentException("Without serialize, the value must be a string or bytes.", nameof(value)),
        };
    }

    /// <summary>Laravel's <c>encryptString</c>: the UTF-8 bytes of <paramref name="value"/>, not serialized.</summary>
    public string EncryptString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return EncryptBytes(Encoding.UTF8.GetBytes(value));
    }

    /// <summary>Encrypts raw bytes (a PHP binary string), not serialized.</summary>
    public string EncryptBytes(ReadOnlySpan<byte> plaintext)
    {
        Span<byte> iv = stackalloc byte[16];
        iv = iv[..IvLength];
        RandomNumberGenerator.Fill(iv);
        return EncryptWithIv(plaintext, iv);
    }

    // Separate from EncryptBytes so the conformance tests can rebuild a recorded payload byte for byte.
    internal string EncryptWithIv(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> iv)
    {
        if (iv.Length != IvLength)
            throw new ArgumentException($"The IV must be {IvLength} bytes for {Cipher}.", nameof(iv));
        string value, mac, tag;
        var ivText = Convert.ToBase64String(iv);
        if (IsAead)
        {
            var ciphertext = new byte[plaintext.Length];
            var tagBytes = new byte[16];
            using (var gcm = new AesGcm(_key, 16))
                gcm.Encrypt(iv, plaintext, ciphertext, tagBytes);
            value = Convert.ToBase64String(ciphertext);
            tag = Convert.ToBase64String(tagBytes);
            mac = string.Empty;
        }
        else
        {
            using var aes = Aes.Create();
            aes.Key = _key;
            value = Convert.ToBase64String(aes.EncryptCbc(plaintext, iv, PaddingMode.PKCS7));
            mac = Mac(ivText, value, _key);
            tag = string.Empty;
        }
        // json_encode(compact('iv', 'value', 'mac', 'tag'), JSON_UNESCAPED_SLASHES): base64 and hex need no escaping.
        var json = $"{{\"iv\":\"{ivText}\",\"value\":\"{value}\",\"mac\":\"{mac}\",\"tag\":\"{tag}\"}}";
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(json));
    }

    private static string Mac(string iv, string value, ReadOnlySpan<byte> key)
    {
        var data = Encoding.UTF8.GetBytes(iv + value);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(key, data, hash);
        return Convert.ToHexStringLower(hash);
    }

    // ---------------------------------------------------------------- decrypting

    /// <summary>
    /// Laravel's <c>decrypt($payload, $unserialize)</c>. With <paramref name="unserialize"/> (the default) the plaintext is
    /// read with PHP's <c>unserialize</c> for <see cref="PhpSerializer"/>'s subset: null, <see cref="bool"/>,
    /// <see cref="long"/>, <see cref="double"/>, <see cref="string"/> or <see cref="Pagination.PhpArray"/>. Without it,
    /// the plaintext is returned as a UTF-8 string. Throws <see cref="DecryptException"/> with Laravel's messages.
    /// </summary>
    public object? Decrypt(string payload, bool unserialize = true)
    {
        var plaintext = DecryptBytes(payload);
        if (!unserialize)
            return ToText(plaintext);
        try
        {
            return PhpSerializer.Unserialize(plaintext);
        }
        catch (NotSupportedException error)
        {
            throw new DecryptException("The payload contains a serialized value LaraNet does not read: " + error.Message, error);
        }
        catch (FormatException error)
        {
            throw new DecryptException("The payload is not a valid serialized value: " + error.Message, error);
        }
    }

    /// <summary>Laravel's <c>decryptString</c>. Throws <see cref="DecryptException"/> when the plaintext is not UTF-8 (use <see cref="DecryptBytes"/>).</summary>
    public string DecryptString(string payload) => ToText(DecryptBytes(payload));

    private static string ToText(byte[] plaintext)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(plaintext);
        }
        catch (DecoderFallbackException error)
        {
            throw new DecryptException("The decrypted value is not UTF-8 text; read it with DecryptBytes.", error);
        }
    }

    /// <summary>Decrypts to raw bytes (a PHP binary string), not unserialized.</summary>
    public byte[] DecryptBytes(string payload)
    {
        var fields = ReadPayload(payload);
        var iv = PhpBase64.Decode(fields.Iv, strict: false);

        // ensureTagIsValid: empty($payload['tag']) is "", "0" or missing.
        byte[]? tag = fields.Tag is null or "" or "0" ? null : PhpBase64.Decode(fields.Tag, strict: false);
        if (IsAead && (tag?.Length ?? 0) != 16)
            throw new DecryptException("Could not decrypt the data.");
        if (!IsAead && tag is not null)
            throw new DecryptException("Unable to use tag because the cipher algorithm does not support AEAD.");

        // openssl_decrypt without OPENSSL_RAW_DATA reads the value with php_base64_decode, which is not strict (recorded:
        // a GCM value with a stray '*' still decrypts in PHP). The MAC or the tag still covers every decoded byte.
        byte[] ciphertext = PhpBase64.Decode(fields.Value, strict: false);

        if (!IsAead)
        {
            // Every key's MAC is computed, so the time does not depend on which key matched; only the first key whose
            // MAC matched decrypts, and only after it matched.
            byte[]? validKey = null;
            var expected = Encoding.UTF8.GetBytes(fields.Mac);
            if (MacMatches(fields, _key, expected))
                validKey = _key;
            foreach (var key in _previousKeys)
            {
                if (MacMatches(fields, key, expected) && validKey is null)
                    validKey = key;
            }
            if (validKey is null)
                throw new DecryptException("The MAC is invalid.");
            if (ciphertext.Length == 0)
                throw new DecryptException("Could not decrypt the data.");
            try
            {
                using var aes = Aes.Create();
                aes.Key = validKey;
                return aes.DecryptCbc(ciphertext, iv, PaddingMode.PKCS7);
            }
            catch (CryptographicException)
            {
                throw new DecryptException("Could not decrypt the data.");
            }
        }

        byte[]? plaintext = null;
        // Every key is tried, so the time does not say which one decrypted; the first that does wins.
        foreach (var key in (ReadOnlySpan<byte[]>)[_key, .. _previousKeys])
        {
            var attempt = new byte[ciphertext.Length];
            try
            {
                using var gcm = new AesGcm(key, 16);
                gcm.Decrypt(iv, ciphertext, tag!, attempt);
                plaintext ??= attempt;
            }
            catch (CryptographicException)
            {
            }
        }
        return plaintext ?? throw new DecryptException("Could not decrypt the data.");
    }

    private static bool MacMatches(Payload fields, byte[] key, byte[] expected)
    {
        var computed = Encoding.ASCII.GetBytes(Mac(fields.Iv, fields.Value, key));
        // hash_equals: different lengths never match; equal lengths compare in constant time.
        return computed.Length == expected.Length && CryptographicOperations.FixedTimeEquals(computed, expected);
    }

    private readonly record struct Payload(string Iv, string Value, string Mac, string? Tag);

    // getJsonPayload and validPayload.
    private Payload ReadPayload(string? payload)
    {
        if (payload is null)
            throw new DecryptException("The payload is invalid.");
        var json = PhpBase64.Decode(payload, strict: false);
        string? iv = null, value = null, mac = null, tag = null;
        bool ivIsString = false, valueIsString = false, macIsString = false, tagIsString = true;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 512 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new DecryptException("The payload is invalid.");
            // json_decode keeps the last of duplicate keys.
            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "iv": Read(property.Value, out iv, out ivIsString); break;
                    case "value": Read(property.Value, out value, out valueIsString); break;
                    case "mac": Read(property.Value, out mac, out macIsString); break;
                    case "tag":
                        Read(property.Value, out tag, out tagIsString);
                        if (property.Value.ValueKind == JsonValueKind.Null)
                            tagIsString = true; // isset() is false for null
                        break;
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new DecryptException("The payload is invalid.");
        }

        if (!ivIsString || !valueIsString || !macIsString || !tagIsString)
            throw new DecryptException("The payload is invalid.");
        byte[] ivBytes;
        try
        {
            ivBytes = PhpBase64.Decode(iv!, strict: true);
        }
        catch (FormatException)
        {
            throw new DecryptException("The payload is invalid.");
        }
        if (ivBytes.Length != IvLength)
            throw new DecryptException("The payload is invalid.");
        return new Payload(iv!, value!, mac!, tag);

        static void Read(JsonElement element, out string? text, out bool isString)
        {
            isString = element.ValueKind == JsonValueKind.String;
            text = isString ? element.GetString() : null;
        }
    }

    /// <summary>
    /// Laravel's <c>Encrypter::appearsEncrypted</c>: strict base64 of a JSON object with <c>iv</c>, <c>value</c> and
    /// <c>mac</c> set (not null). Nothing is decrypted.
    /// </summary>
    public static bool AppearsEncrypted(string? value)
    {
        if (value is null)
            return false;
        byte[] decoded;
        try
        {
            decoded = PhpBase64.Decode(value, strict: true);
        }
        catch (FormatException)
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(decoded, new JsonDocumentOptions { MaxDepth = 512 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            bool iv = false, val = false, mac = false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var set = property.Value.ValueKind != JsonValueKind.Null;
                switch (property.Name)
                {
                    case "iv": iv = set; break;
                    case "value": val = set; break;
                    case "mac": mac = set; break;
                }
            }
            return iv && val && mac;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Laravel's <c>Illuminate\Contracts\Encryption\DecryptException</c>.</summary>
public sealed class DecryptException : Exception
{
    public DecryptException(string message) : base(message) { }

    public DecryptException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Laravel's <c>Illuminate\Contracts\Encryption\EncryptException</c>.</summary>
public sealed class EncryptException : Exception
{
    public EncryptException(string message) : base(message) { }
}

/// <summary>PHP's <c>base64_decode</c>, strict and not.</summary>
internal static class PhpBase64
{
    // php_base64_decode_ex's table: -1 whitespace (skipped), -2 invalid.
    private static int Value(byte c) => c switch
    {
        >= (byte)'A' and <= (byte)'Z' => c - 'A',
        >= (byte)'a' and <= (byte)'z' => c - 'a' + 26,
        >= (byte)'0' and <= (byte)'9' => c - '0' + 52,
        (byte)'+' => 62,
        (byte)'/' => 63,
        (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)' ' => -1,
        _ => -2,
    };

    /// <summary>
    /// Decodes as PHP does. Not strict: characters outside the alphabet and padding anywhere are skipped. Strict:
    /// whitespace is skipped, anything else outside the alphabet, data after padding, a lone final character or wrong
    /// padding throws <see cref="FormatException"/>.
    /// </summary>
    public static byte[] Decode(string text, bool strict)
    {
        // PHP reads the bytes of the string; a JSON string arrives as UTF-8.
        var input = Encoding.UTF8.GetBytes(text);
        var result = new byte[input.Length * 3 / 4 + 3];
        int i = 0, j = 0, padding = 0;
        foreach (var c in input)
        {
            if (c == (byte)'=')
            {
                padding++;
                continue;
            }
            var ch = Value(c);
            if (!strict)
            {
                if (ch < 0)
                    continue;
            }
            else
            {
                if (ch == -1)
                    continue;
                if (ch == -2 || padding > 0)
                    throw new FormatException("Invalid base64.");
            }
            switch (i % 4)
            {
                case 0:
                    result[j] = (byte)(ch << 2);
                    break;
                case 1:
                    result[j++] |= (byte)(ch >> 4);
                    result[j] = (byte)((ch & 0x0f) << 4);
                    break;
                case 2:
                    result[j++] |= (byte)(ch >> 2);
                    result[j] = (byte)((ch & 0x03) << 6);
                    break;
                case 3:
                    result[j++] |= (byte)ch;
                    break;
            }
            i++;
        }
        if (strict && i % 4 == 1)
            throw new FormatException("Invalid base64.");
        if (strict && padding > 0 && (padding > 2 || (i + padding) % 4 != 0))
            throw new FormatException("Invalid base64.");
        return result.AsSpan(0, j).ToArray();
    }
}
