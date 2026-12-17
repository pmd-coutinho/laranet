using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Core.Broadcasting;

/// <summary>The Pusher signatures: channel authorization and HTTP API request signing.</summary>
public static class BroadcastSignatures
{
    /// <summary>Lowercase hex HMAC-SHA256 of <paramref name="value"/> under <paramref name="secret"/> (PHP's <c>hash_hmac('sha256', ...)</c>).</summary>
    public static string HmacSha256Hex(string secret, string value)
        => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(value)));

    /// <summary>Lowercase hex MD5 (PHP's <c>md5()</c>), for <c>body_md5</c>.</summary>
    public static string Md5Hex(ReadOnlySpan<byte> body)
    {
#pragma warning disable CA5351 // The Pusher HTTP API defines body_md5; it is not used for security.
        return Convert.ToHexStringLower(MD5.HashData(body));
#pragma warning restore CA5351
    }

    /// <summary>
    /// The channel authorization string: <c>key:hex(HMAC-SHA256(secret, "socket_id:channel[:channel_data]"))</c>
    /// (pusher-php-server's <c>authorizeChannel</c>).
    /// </summary>
    public static string ChannelAuth(string key, string secret, string socketId, string channel, string? channelData = null)
        => key + ":" + HmacSha256Hex(secret, socketId + ":" + channel + (string.IsNullOrEmpty(channelData) ? string.Empty : ":" + channelData));

    /// <summary>
    /// The string an HTTP API request signs: <c>METHOD\npath\nk=v&amp;k=v</c> with the parameters sorted by key
    /// (<c>ksort</c>), as pusher-php-server's <c>build_auth_query_params</c> and Reverb's controller build it.
    /// </summary>
    public static string StringToSign(string method, string path, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var sorted = parameters.OrderBy(p => p.Key, StringComparer.Ordinal);
        return method + "\n" + path + "\n" + string.Join('&', sorted.Select(p => p.Key + "=" + p.Value));
    }

    /// <summary>
    /// Whether <paramref name="given"/> is the request's signature: the lowercase hex HMAC-SHA256 of
    /// <see cref="StringToSign"/>, compared in fixed time. Same result as comparing with
    /// <c>HmacSha256Hex(secret, StringToSign(...))</c>, without most of its intermediate strings and arrays: the HTTP
    /// API checks one on every broadcast trigger.
    /// Sorts <paramref name="parameters"/> in place (their keys are unique).
    /// </summary>
    internal static bool RequestSignatureMatches(string secret, string method, string path, List<KeyValuePair<string, string>> parameters, string given)
    {
        parameters.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        var builder = new StringBuilder(method.Length + path.Length + 2 + parameters.Count * 32);
        builder.Append(method).Append('\n').Append(path).Append('\n');
        for (var i = 0; i < parameters.Count; i++)
        {
            if (i > 0)
                builder.Append('&');
            builder.Append(parameters[i].Key).Append('=').Append(parameters[i].Value);
        }
        // One string, encoded whole (encoding the builder's chunks one by one would split a surrogate pair).
        var value = builder.ToString();
        var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(value.Length));
        var key = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(secret.Length));
        try
        {
            var written = Encoding.UTF8.GetBytes(value, buffer);
            var keyLength = Encoding.UTF8.GetBytes(secret, key);
            Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
            HMACSHA256.HashData(key.AsSpan(0, keyLength), buffer.AsSpan(0, written), hash);
            Span<char> expected = stackalloc char[HMACSHA256.HashSizeInBytes * 2];
            Convert.TryToHexStringLower(hash, expected, out _);
            // As comparing the ASCII bytes of the hex with the UTF-8 bytes of the given string: a non-ASCII character
            // never equals a hex digit, and a different length never matches.
            return CryptographicOperations.FixedTimeEquals(
                MemoryMarshal.AsBytes(expected), MemoryMarshal.AsBytes(given.AsSpan()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            ArrayPool<byte>.Shared.Return(key);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The query parameters of a signed HTTP API request (pusher-php-server's <c>build_auth_query_params</c>):
    /// <c>auth_key</c>, <c>auth_timestamp</c>, <c>auth_version</c>, <c>body_md5</c> when there is a body, the
    /// extra parameters, and <c>auth_signature</c>.
    /// </summary>
    public static List<KeyValuePair<string, string>> SignRequest(
        string key, string secret, string method, string path, ReadOnlySpan<byte> body, long timestamp,
        IEnumerable<KeyValuePair<string, string>>? extra = null)
    {
        var parameters = new List<KeyValuePair<string, string>>
        {
            new("auth_key", key),
            new("auth_timestamp", timestamp.ToString(CultureInfo.InvariantCulture)),
            new("auth_version", "1.0"),
        };
        if (body.Length > 0)
            parameters.Add(new("body_md5", Md5Hex(body)));
        if (extra is not null)
            parameters.AddRange(extra);
        var signature = HmacSha256Hex(secret, StringToSign(method, path, parameters));
        parameters.Add(new("auth_signature", signature));
        return parameters;
    }
}
