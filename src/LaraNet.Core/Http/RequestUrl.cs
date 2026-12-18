using System.Globalization;
using System.Net;
using LaraNet.Core.Http.Middleware;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Http;

/// <summary>
/// M25: the request's scheme, host, port and client addresses as Symfony's <c>Request</c> reports them, believing a
/// forwarded header only when the connection comes from a proxy <see cref="TrustProxies"/> trusts (or, for
/// applications configured before M25, one of <c>WebOptions.TrustedProxies</c>). From anyone else a forged
/// <c>X-Forwarded-For</c>, <c>-Proto</c>, <c>-Host</c> or <c>-Port</c> changes nothing.
/// </summary>
/// <remarks>
/// When a trusted proxy sends a header with several comma-separated values, LaraNet reads the rightmost one, the
/// value the nearest proxy wrote; Symfony reads the leftmost one, which a client can supply through a proxy that
/// appends instead of replacing. A single value, the usual case, reads the same.
/// </remarks>
public static class RequestUrlExtensions
{
    /// <summary>Laravel's legacy headers for <c>WebOptions.TrustedProxies</c>: For, Proto and Host.</summary>
    private const TrustedHeaders LegacyHeaders = TrustedHeaders.XForwardedFor | TrustedHeaders.XForwardedProto | TrustedHeaders.XForwardedHost;

    /// <summary>The headers believed for this request, or <see cref="TrustedHeaders.None"/> when its peer is not trusted.</summary>
    internal static TrustedHeaders TrustedHeadersOf(Request request)
    {
        if (request.Raw?.HttpContext.Connection.RemoteIpAddress is not { } remote)
            return TrustedHeaders.None;
        if (request.ProxyTrust is { } trust)
            return trust.Trusts(remote, isPeer: true) ? trust.Headers : TrustedHeaders.None;
        if (request.Services?.GetService<Web.WebOptions>() is { TrustedProxies.Count: > 0 } web)
        {
            remote = TrustProxies.Normalize(remote);
            foreach (var network in web.TrustedProxies)
            {
                if (network.Contains(remote))
                    return LegacyHeaders;
            }
        }
        return TrustedHeaders.None;
    }

    private static bool Trusts(Request request, IPAddress address)
    {
        if (request.ProxyTrust is { } trust)
            return trust.Trusts(address, isPeer: false);
        if (request.Services?.GetService<Web.WebOptions>() is { } web)
        {
            address = TrustProxies.Normalize(address);
            foreach (var network in web.TrustedProxies)
            {
                if (network.Contains(address))
                    return true;
            }
        }
        return false;
    }

    private static string? Forwarded(Request request, TrustedHeaders trusted, TrustedHeaders header, string name)
        => (trusted & header) == header ? Rightmost(request.Header(name)) : null;

    internal static string? Rightmost(string? header)
    {
        if (string.IsNullOrEmpty(header))
            return null;
        var comma = header.LastIndexOf(',');
        var value = (comma >= 0 ? header[(comma + 1)..] : header).Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary><c>$request-&gt;isSecure()</c>: HTTPS, or a trusted proxy's <c>X-Forwarded-Proto</c> of https, on, ssl or 1.</summary>
    public static bool IsSecure(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var trusted = TrustedHeadersOf(request);
        if (Forwarded(request, trusted, TrustedHeaders.XForwardedProto, "X-Forwarded-Proto") is { } proto)
            return proto.Equals("https", StringComparison.OrdinalIgnoreCase) || proto.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                   proto.Equals("ssl", StringComparison.OrdinalIgnoreCase) || proto == "1";
        return string.Equals(request.Raw?.Scheme, "https", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><c>$request-&gt;getScheme()</c>: <c>https</c> or <c>http</c>.</summary>
    public static string Scheme(this Request request) => request.IsSecure() ? "https" : "http";

    /// <summary>
    /// <c>$request-&gt;getHost()</c>: a trusted proxy's <c>X-Forwarded-Host</c>, else <c>Host</c>, lowercased, without the
    /// port. A host with characters a host cannot have is Symfony's "Invalid Host", which Laravel answers 404
    /// "Bad hostname provided." (thrown as <see cref="Exceptions.NotFoundHttpException"/>).
    /// </summary>
    public static string Host(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var host = RawHost(request);
        if (string.IsNullOrEmpty(host))
            return request.Raw?.HttpContext.Connection.LocalIpAddress?.ToString() ?? string.Empty;
        host = StripPort(host.Trim()).ToLowerInvariant();
        if (!IsValidHost(host))
            throw new Exceptions.NotFoundHttpException("Bad hostname provided.");
        return host;
    }

    /// <summary>
    /// The scheme the client used, for code that builds absolute URLs: the trusted proxy's when there is one, else the
    /// connection's; <c>http</c> for a request without a connection.
    /// </summary>
    internal static string OriginScheme(Request request)
        => request.WebState?.Scheme ?? (request.Raw is null ? "http" : request.Scheme());

    /// <summary>
    /// The host and port the client used (a trusted proxy's <c>X-Forwarded-Host</c>/<c>-Port</c> when there is one,
    /// else <c>Host</c>), or null without a Host header.
    /// </summary>
    internal static string? OriginHost(Request request)
    {
        if (request.WebState is { Host: { Length: > 0 } host })
            return host;
        var trusted = TrustedHeadersOf(request);
        if ((trusted & (TrustedHeaders.XForwardedHost | TrustedHeaders.XForwardedPort)) != 0 &&
            (request.Header("X-Forwarded-Host") is not null || request.Header("X-Forwarded-Port") is not null))
        {
            try
            {
                return request.HttpHost();
            }
            catch (Exceptions.NotFoundHttpException)
            {
            }
        }
        return request.Header("Host");
    }

    private static string? RawHost(Request request)
        => Forwarded(request, TrustedHeadersOf(request), TrustedHeaders.XForwardedHost, "X-Forwarded-Host") ?? request.Header("Host");

    // Symfony's preg_replace('/:\d+$/', '', $host): only a numeric port is removed. Anything else after a colon stays,
    // so "app.test:abc" is that whole host (which no trusted-host pattern matches), never "app.test".
    private static string StripPort(string host)
    {
        var end = host.Length;
        var digits = end;
        while (digits > 0 && char.IsAsciiDigit(host[digits - 1]))
            digits--;
        return digits < end && digits > 0 && host[digits - 1] == ':' ? host[..(digits - 1)] : host;
    }

    // Symfony: preg_replace('/(?:^\[)?[a-zA-Z0-9-:\]_]+\.?/', '', $host) must leave nothing.
    private static bool IsValidHost(string host)
    {
        foreach (var c in host)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or ':' or ']' or '_' or '.' or '['))
                return false;
        }
        return true;
    }

    /// <summary>
    /// <c>$request-&gt;getPort()</c>: a trusted <c>X-Forwarded-Port</c>, else the port of a trusted <c>X-Forwarded-Host</c>,
    /// else of <c>Host</c>, else 443 or 80 for the scheme.
    /// </summary>
    public static int Port(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var trusted = TrustedHeadersOf(request);
        string? host;
        if (Forwarded(request, trusted, TrustedHeaders.XForwardedPort, "X-Forwarded-Port") is { } port)
            host = "0.0.0.0:" + port;
        else if (Forwarded(request, trusted, TrustedHeaders.XForwardedHost, "X-Forwarded-Host") is { } forwardedHost)
            host = forwardedHost;
        else if (request.Header("Host") is not { Length: > 0 } header)
            return request.Raw?.HttpContext.Connection.LocalPort ?? 80;
        else
            host = header;

        var colon = host.StartsWith('[') ? host.IndexOf(':', Math.Max(0, host.LastIndexOf(']'))) : host.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < host.Length)
        {
            // PHP's (int) cast: the leading digits.
            var digits = 0;
            var rest = host.AsSpan(colon + 1);
            while (digits < rest.Length && char.IsAsciiDigit(rest[digits]))
                digits++;
            return digits == 0 ? 0 : int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
        }
        return request.Scheme() == "https" ? 443 : 80;
    }

    /// <summary><c>$request-&gt;getHttpHost()</c>: the host, with the port unless it is the scheme's default.</summary>
    public static string HttpHost(this Request request)
    {
        var scheme = request.Scheme();
        var port = request.Port();
        var host = request.Host();
        return (scheme == "http" && port == 80) || (scheme == "https" && port == 443) ? host : host + ":" + port.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary><c>$request-&gt;getSchemeAndHttpHost()</c>.</summary>
    public static string SchemeAndHttpHost(this Request request) => request.Scheme() + "://" + request.HttpHost();

    /// <summary>
    /// <c>$request-&gt;ips()</c>, Symfony's <c>getClientIps()</c>: the peer alone unless it is a trusted proxy; otherwise
    /// the <c>X-Forwarded-For</c> entries and the peer, with malformed entries and trusted proxies removed, nearest the
    /// client first. When every entry is a trusted proxy, the first of them.
    /// </summary>
    public static IReadOnlyList<string> Ips(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Raw?.HttpContext.Connection.RemoteIpAddress is not { } peer)
            return [];
        var remote = TrustProxies.Normalize(peer);
        var trusted = TrustedHeadersOf(request);
        if ((trusted & TrustedHeaders.XForwardedFor) == 0 || request.Header("X-Forwarded-For") is not { Length: > 0 } header)
            return [remote.ToString()];
        var chain = new List<string>();
        foreach (var entry in header.Split(','))
            chain.Add(entry.Trim());
        chain.Add(remote.ToString());
        var kept = new List<string>(chain.Count);
        string? firstTrusted = null;
        foreach (var entry in chain)
        {
            if (!TryParseEntry(entry, out var address))
                continue;
            if (IsTrustedProxy(request, address, remote))
            {
                firstTrusted ??= address.ToString();
                continue;
            }
            kept.Add(address.ToString());
        }
        if (kept.Count == 0)
            return firstTrusted is null ? [] : [firstTrusted];
        kept.Reverse();
        return kept;
    }

    /// <summary><c>$request-&gt;ip()</c>: the first of <see cref="Ips"/>.</summary>
    public static string? Ip(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Raw?.HttpContext.Connection.RemoteIpAddress is not { } peer)
            return null;
        // The common case, no trusted forwarded address: the peer, without building the chain.
        if ((TrustedHeadersOf(request) & TrustedHeaders.XForwardedFor) == 0 || string.IsNullOrEmpty(request.Header("X-Forwarded-For")))
            return TrustProxies.Normalize(peer).ToString();
        return request.Ips() is { Count: > 0 } ips ? ips[0] : null;
    }

    // IpUtils::checkIp against the trusted proxies; for '*' Laravel trusts [REMOTE_ADDR], the peer's own address.
    private static bool IsTrustedProxy(Request request, IPAddress address, IPAddress remote)
        => (request.ProxyTrust is { TrustsCallingPeer: true } && address.Equals(remote)) || Trusts(request, address);

    /// <summary>An <c>X-Forwarded-For</c> entry: an address, <c>1.2.3.4:5678</c> or <c>[::1]:5678</c>.</summary>
    internal static bool TryParseEntry(string entry, out IPAddress address)
    {
        var text = entry.AsSpan().Trim();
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
        address = TrustProxies.Normalize(parsed);
        return true;
    }
}
