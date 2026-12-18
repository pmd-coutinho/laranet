using System.Net;
using System.Text.RegularExpressions;
using LaraNet.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Http.Middleware;

/// <summary>The forwarded headers a trusted proxy may set (Symfony's <c>Request::HEADER_*</c> bits).</summary>
/// <remarks>
/// <see cref="Forwarded"/> (RFC 7239) is not read by LaraNet, and asking for it is refused when
/// <see cref="TrustProxies"/> is built rather than silently ignored. <see cref="XForwardedPrefix"/> is read, as
/// Symfony reads it, from a trusted proxy only: the first value, when it is a plain path (see
/// <see cref="RequestRootExtensions.BaseUrl"/>), becomes part of the request's base URL, which every generated URL
/// (routes, redirects, signed URLs, pagination, asset tags) starts with. It never changes routing.
/// </remarks>
[Flags]
public enum TrustedHeaders
{
    None = 0,
    /// <summary>RFC 7239 <c>Forwarded</c>. Not supported: refused by <see cref="TrustProxies"/>.</summary>
    Forwarded = 0b000001,
    XForwardedFor = 0b000010,
    XForwardedHost = 0b000100,
    XForwardedProto = 0b001000,
    XForwardedPort = 0b010000,
    /// <summary><c>X-Forwarded-Prefix</c>: the path the proxy removed before forwarding (a trusted proxy only).</summary>
    XForwardedPrefix = 0b100000,
    /// <summary>Amazon's load balancers: For, Proto and Port.</summary>
    XForwardedAwsElb = 0b011010,
    /// <summary>Traefik: For, Host, Port, Proto and Prefix.</summary>
    XForwardedTraefik = 0b111110,
    /// <summary>Laravel's <c>TrustProxies::$headers</c> default: For, Host, Port, Proto, Prefix (and the AWS ELB set).</summary>
    LaravelDefault = XForwardedFor | XForwardedHost | XForwardedPort | XForwardedProto | XForwardedPrefix | XForwardedAwsElb,
}

/// <summary>
/// Laravel's <c>TrustProxies</c>. By default no proxy is trusted, and a forwarded header changes nothing: not the
/// client IP, not the scheme (secure cookies, generated URLs, HTTPS redirects), not the host or the port. Configure it
/// with <c>m.TrustProxies(at: ["10.0.0.0/8"])</c> (addresses, CIDR ranges, <c>REMOTE_ADDR</c>, or <c>*</c> for whatever
/// peer connects, which Laravel also spells <c>**</c>). A request from a trusted peer is then read through its
/// <c>X-Forwarded-*</c> headers by <c>request.ClientIp()</c>, <c>request.Scheme()</c>, <c>request.Host()</c> and the rest.
/// </summary>
public sealed class TrustProxies : IMiddleware
{
    private readonly IPNetwork[] _networks;

    /// <summary>Trusts nothing (Laravel's default).</summary>
    public TrustProxies() : this(null)
    {
    }

    /// <summary>Trusts <paramref name="at"/> for <paramref name="headers"/> (Laravel's <c>TrustProxies::at</c> and <c>withHeaders</c>).</summary>
    public TrustProxies(IEnumerable<string>? at, TrustedHeaders headers = TrustedHeaders.LaravelDefault)
    {
        var networks = new List<IPNetwork>();
        foreach (var raw in at ?? [])
        {
            foreach (var entry in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (entry is "*" or "**" or "REMOTE_ADDR")
                    TrustsCallingPeer = true;
                else
                    networks.Add(ParseNetwork(entry));
            }
        }
        _networks = [.. networks];
        if ((headers & TrustedHeaders.Forwarded) != 0)
            throw new ArgumentException(
                "TrustProxies: the Forwarded header (RFC 7239) is not read by LaraNet. Leave it out and have the proxy send the X-Forwarded-* headers.",
                nameof(headers));
        Headers = headers;
    }

    /// <summary>Trusts the connecting peer, whatever it is (<c>*</c>, <c>**</c> or <c>REMOTE_ADDR</c>).</summary>
    public bool TrustsCallingPeer { get; }

    /// <summary>The trusted networks.</summary>
    public IReadOnlyList<IPNetwork> Networks => _networks;

    /// <summary>The headers read from a trusted proxy.</summary>
    public TrustedHeaders Headers { get; }

    /// <summary>True when anything is trusted.</summary>
    public bool TrustsAnything => TrustsCallingPeer || _networks.Length > 0;

    /// <summary>An address or CIDR range, as Symfony's <c>IpUtils::checkIp</c> accepts them.</summary>
    internal static IPNetwork ParseNetwork(string entry)
    {
        if (entry.Contains('/'))
        {
            if (IPNetwork.TryParse(entry, out var network))
                return network;
            // Symfony accepts a host address with a mask (192.168.1.10/24): use its network.
            var slash = entry.IndexOf('/');
            if (IPAddress.TryParse(entry.AsSpan(0, slash), out var host) && int.TryParse(entry.AsSpan(slash + 1), out var bits))
                return new IPNetwork(Mask(host, bits), bits);
        }
        else if (IPAddress.TryParse(entry, out var address))
        {
            address = Normalize(address);
            return new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        }
        throw new ArgumentException($"TrustProxies: '{entry}' is not an IP address or CIDR range.", nameof(entry));
    }

    private static IPAddress Mask(IPAddress address, int bits)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var keep = Math.Clamp(bits - i * 8, 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - keep));
        }
        return new IPAddress(bytes);
    }

    internal static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>True when <paramref name="address"/> is one of the trusted proxies (the calling peer counts for <c>*</c>).</summary>
    internal bool Trusts(IPAddress address, bool isPeer)
    {
        if (isPeer && TrustsCallingPeer)
            return true;
        address = Normalize(address);
        foreach (var network in _networks)
        {
            if (network.Contains(address))
                return true;
        }
        return false;
    }

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (TrustsAnything)
            request.Layer = (request.Layer ?? RequestLayerState.Empty).WithTrust(this);
        return next(request);
    }
}

/// <summary>
/// Laravel's <c>TrustHosts</c>: outside the <c>local</c> and <c>testing</c> environments, a request whose host
/// (<c>Host</c>, or a trusted proxy's <c>X-Forwarded-Host</c>) matches none of the patterns is answered 404 "Bad hostname
/// provided." before it reaches a route, so a forged host can never end up in a generated URL, a password reset link or
/// a signed URL. The default pattern is every subdomain of <c>app.url</c>.
/// </summary>
/// <remarks>
/// Two deliberate differences from Laravel, both for safety: the check runs on every request, where Symfony checks
/// only when something reads the host; and each pattern must match the whole host (it is anchored), where Symfony's
/// <c>{pattern}i</c> also matches a host that merely contains it (<c>example.com.attacker.test</c>).
/// </remarks>
public sealed class TrustHosts : IMiddleware
{
    private readonly Regex[] _patterns;
    private readonly bool _enabled;

    /// <summary>
    /// <paramref name="hosts"/> are regular expressions (Laravel's <c>TrustHosts::at</c>); null trusts every subdomain of
    /// <paramref name="appUrl"/>. <paramref name="subdomains"/> adds that pattern to the given hosts.
    /// <paramref name="enabled"/> is false in the <c>local</c> and <c>testing</c> environments.
    /// </summary>
    public TrustHosts(IEnumerable<string>? hosts, bool subdomains, string? appUrl, bool enabled = true)
    {
        var patterns = new List<string>();
        if (hosts is null)
        {
            if (AllSubdomainsOf(appUrl) is { } own)
                patterns.Add(own);
        }
        else
        {
            patterns.AddRange(hosts.Where(static h => !string.IsNullOrEmpty(h)));
            if (subdomains && AllSubdomainsOf(appUrl) is { } own)
                patterns.Add(own);
        }
        _patterns = patterns
            .Select(static p => Compile("^(?:" + p + ")$"))
            .ToArray();
        _enabled = enabled && _patterns.Length > 0;
    }

    // The host is the attacker's input: a linear-time engine, so no pattern can be made to backtrack (the app.url
    // pattern ^(.+\.)?host$ would be quadratic). A pattern the engine cannot run (a backreference, a lookaround) falls
    // back to the backtracking engine with a 50 ms limit, which answers 404 when it runs out.
    private static Regex Compile(string pattern)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        try
        {
            return new Regex(pattern, options | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            return new Regex(pattern, options, TimeSpan.FromMilliseconds(50));
        }
    }

    /// <summary>Built from the configuration: <c>app.url</c> and the environment.</summary>
    internal static TrustHosts FromServices(IServiceProvider services, IEnumerable<string>? hosts, bool subdomains)
    {
        var config = services.GetService<ConfigRepository>();
        var appUrl = config?.Get("app.url") as string;
        var environment = services.GetService<ApplicationEnvironment>();
        var enabled = environment is null || (!environment.IsLocal() && !environment.RunningUnitTests());
        return new TrustHosts(hosts, subdomains, appUrl, enabled);
    }

    /// <summary>The patterns, anchored.</summary>
    public IReadOnlyList<string> Patterns => _patterns.Select(static p => p.ToString()).ToArray();

    /// <summary>The engine options of each pattern (tests check that the linear engine is used).</summary>
    internal IReadOnlyList<RegexOptions> PatternOptions => _patterns.Select(static p => p.Options).ToArray();

    /// <summary><c>allSubdomainsOfApplicationUrl()</c>: <c>^(.+\.)?{host}$</c>.</summary>
    internal static string? AllSubdomainsOf(string? appUrl)
        => Uri.TryCreate(appUrl, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? "^(.+\\.)?" + Regex.Escape(uri.Host.TrimStart('[').TrimEnd(']')) + "$"
            : null;

    /// <summary>True when <paramref name="host"/> (without port) is trusted.</summary>
    public bool IsTrusted(string host)
    {
        if (!_enabled)
            return true;
        foreach (var pattern in _patterns)
        {
            try
            {
                if (pattern.IsMatch(host))
                    return true;
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        return false;
    }

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (!_enabled)
            return next(request);
        // request.Host() throws for a malformed host (Symfony's "Invalid Host"), which Laravel also answers 404.
        if (!IsTrusted(request.Host()))
            throw new Exceptions.NotFoundHttpException("Bad hostname provided.");
        return next(request);
    }
}
