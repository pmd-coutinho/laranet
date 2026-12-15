using System.Net;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Web;

/// <summary>
/// Laravel's <c>$request-&gt;ip()</c>: the client's address, read from <c>X-Forwarded-For</c> only when the peer is
/// one of <see cref="WebOptions.TrustedProxies"/>. Behind a load balancer every request arrives from the balancer's
/// address, so anything keyed on the raw peer (login lockouts, rate limits) would put every client in one bucket.
/// </summary>
public static class ClientIpExtensions
{
    /// <summary>
    /// The client's address as text (IPv4-mapped IPv6 written as IPv4), or null when the request has no connection.
    /// With a trusted peer, the <c>X-Forwarded-For</c> entries are walked from the right, skipping trusted proxies,
    /// and the first untrusted one is the client, as Symfony's <c>getClientIps()</c> does; an entry that is not an
    /// address stops the walk and the last good one is used. A spoofed header from an untrusted peer is ignored.
    /// </summary>
    public static string? ClientIp(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Raw?.HttpContext.Connection.RemoteIpAddress is not { } remote)
            return null;
        remote = Normalize(remote);
        var options = request.Services?.GetService<WebOptions>();
        if (options is null || options.TrustedProxies.Count == 0 || !IsTrusted(remote, options))
            return remote.ToString();

        var header = request.Header("X-Forwarded-For");
        if (string.IsNullOrWhiteSpace(header))
            return remote.ToString();

        var client = remote;
        var entries = header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = entries.Length - 1; i >= 0; i--)
        {
            if (!TryParse(entries[i], out var address))
                break;
            client = address;
            if (!IsTrusted(address, options))
                break;
        }
        return client.ToString();
    }

    private static bool IsTrusted(IPAddress address, WebOptions options)
    {
        foreach (var network in options.TrustedProxies)
        {
            if (network.Contains(address))
                return true;
        }
        return false;
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    // An entry is an address, an IPv4 address with a port (1.2.3.4:5678) or a bracketed IPv6 one ([::1]:5678).
    private static bool TryParse(string entry, out IPAddress address)
    {
        var text = entry.AsSpan();
        if (text.Length > 0 && text[0] == '[')
        {
            var close = text.IndexOf(']');
            if (close < 0)
            {
                address = IPAddress.None;
                return false;
            }
            text = text[1..close];
        }
        else if (text.IndexOf(':') is var colon and >= 0 && text.LastIndexOf(':') == colon)
        {
            text = text[..colon];
        }
        if (!IPAddress.TryParse(text, out var parsed))
        {
            address = IPAddress.None;
            return false;
        }
        address = Normalize(parsed);
        return true;
    }
}
