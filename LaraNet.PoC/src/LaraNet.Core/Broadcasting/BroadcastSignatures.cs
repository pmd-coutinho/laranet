using System.Globalization;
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
