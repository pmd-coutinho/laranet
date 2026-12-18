using LaraNet.Core.Http;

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
    /// With a trusted peer (M25's <c>TrustProxies</c>, or <see cref="WebOptions.TrustedProxies"/>), Symfony's
    /// <c>getClientIps()</c>: the <c>X-Forwarded-For</c> entries and the peer, malformed entries and trusted proxies
    /// removed, the rightmost remaining one first. A spoofed header from an untrusted peer is ignored.
    /// </summary>
    public static string? ClientIp(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        // M25: one implementation with TrustProxies and Symfony's getClientIps().
        return request.Ip();
    }
}
