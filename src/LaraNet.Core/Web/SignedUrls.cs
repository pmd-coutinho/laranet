using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Web;

/// <summary>
/// Laravel's signed URLs (<c>URL::signedRoute</c>, <c>URL::temporarySignedRoute</c>, <c>hasValidSignature</c>):
/// an HMAC-SHA256 of the full URL, keyed with the app key string as Laravel keys it, in a <c>signature</c> query
/// value, with an optional <c>expires</c> Unix time inside the signed part. Signatures are compared in fixed time
/// against the current key and every previous key. A URL Laravel signed with the same <c>APP_KEY</c> verifies here,
/// and the reverse (see <c>conformance/m17-laravel</c>).
/// </summary>
public sealed class UrlSigner(UrlGenerator urls, AppKey key, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// The root absolute URLs use, for example <c>https://example.com</c> or <c>https://example.com/app</c> (Laravel's
    /// <c>URL::forceRootUrl</c> or <c>APP_URL</c>); it is used as it is and no base path is added to it. Null: the
    /// request's own root (<see cref="RequestRootExtensions.Root"/>: scheme, host and base path, through trusted proxies).
    /// </summary>
    public string? Root { get; init; }

    /// <summary><c>URL::signedRoute($name, $parameters, $expiration, $absolute)</c>.</summary>
    public string SignedRoute(Request? request, string name, IEnumerable<(string Name, string? Value)> parameters, DateTimeOffset? expiration = null, bool absolute = true)
    {
        var list = parameters.ToList();
        foreach (var (parameter, _) in list)
        {
            if (parameter == "signature")
                throw new ArgumentException("\"Signature\" is a reserved parameter when generating signed routes. Please rename your route parameter.", nameof(parameters));
            if (parameter == "expires")
                throw new ArgumentException("\"Expires\" is a reserved parameter when generating signed routes. Please rename your route parameter.", nameof(parameters));
        }
        // A PHP array: a repeated key keeps its first position and its last value.
        list = LaravelRouteUrl.Distinct(list);
        if (expiration is { } expires)
            list.Add(("expires", expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        // ksort, with PHP 8's key comparison: the signed string does not depend on argument order.
        LaravelRouteUrl.KeySort(list);

        var unsigned = Url(request, name, list, absolute);
        list.Add(("signature", Sign(unsigned, key.Current)));
        return Url(request, name, list, absolute);
    }

    /// <summary><c>URL::signedRoute</c> with parameters as tuples.</summary>
    public string SignedRoute(Request? request, string name, params (string Name, string? Value)[] parameters)
        => SignedRoute(request, name, parameters, null, true);

    /// <summary><c>URL::temporarySignedRoute($name, $expiration, $parameters, $absolute)</c>.</summary>
    public string TemporarySignedRoute(Request? request, string name, DateTimeOffset expiration, IEnumerable<(string Name, string? Value)> parameters, bool absolute = true)
        => SignedRoute(request, name, parameters, expiration, absolute);

    /// <summary><c>URL::temporarySignedRoute</c> that expires <paramref name="lifetime"/> from now.</summary>
    public string TemporarySignedRoute(Request? request, string name, TimeSpan lifetime, params (string Name, string? Value)[] parameters)
        => SignedRoute(request, name, parameters, _time.GetUtcNow() + lifetime, true);

    /// <summary>
    /// Laravel's <c>route($name, $parameters, $absolute)</c> with Laravel's encoding (the URL the password reset mail
    /// links to): route parameters by name, the others as the query string in the order given.
    /// </summary>
    public string Route(Request? request, string name, IEnumerable<(string Name, string? Value)> parameters, bool absolute = true)
        => Url(request, name, LaravelRouteUrl.Distinct(parameters.ToList()), absolute);

    /// <summary>
    /// Signs an already-built relative URL (a path starting with <c>/</c>, then an optional query) so that
    /// <see cref="HasValidRelativeSignature"/> accepts it, and returns it with the <c>signature</c> appended. The caller
    /// owns the encoding: the HMAC covers the path and query exactly as given (trailing slashes trimmed, as
    /// hasCorrectSignature trims them). Use this for URLs that are not named routes (signed storage URLs).
    /// </summary>
    public string SignRelative(string pathAndQuery)
    {
        ArgumentException.ThrowIfNullOrEmpty(pathAndQuery);
        if (pathAndQuery[0] != '/')
            throw new ArgumentException("A relative signed URL must start with '/'.", nameof(pathAndQuery));
        var question = pathAndQuery.IndexOf('?');
        var path = question >= 0 ? pathAndQuery[..question] : pathAndQuery;
        var query = question >= 0 ? pathAndQuery[(question + 1)..] : string.Empty;
        if (query.Split('&').Any(static p => p == "signature" || p.StartsWith("signature=", StringComparison.Ordinal)))
            throw new ArgumentException("The URL already has a signature.", nameof(pathAndQuery));
        var canonical = ("/" + path.Trim('/') + "?" + query).TrimEnd('?');
        return pathAndQuery + (question >= 0 ? "&" : "?") + "signature=" + Sign(canonical, key.Current);
    }

    /// <summary>The same signer with absolute URLs rooted at <paramref name="root"/> (<c>APP_URL</c>), for mail sent outside a request.</summary>
    public UrlSigner WithRoot(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        return new UrlSigner(urls, key, _time) { Root = root };
    }

    /// <summary><c>$request-&gt;hasValidSignature($absolute)</c>: the signature is correct and has not expired.</summary>
    public bool HasValidSignature(Request request, bool absolute = true, IReadOnlyCollection<string>? ignoreQuery = null)
        => HasCorrectSignature(request, absolute, ignoreQuery) && SignatureHasNotExpired(request);

    /// <summary><c>hasValidRelativeSignature</c>.</summary>
    public bool HasValidRelativeSignature(Request request, IReadOnlyCollection<string>? ignoreQuery = null)
        => HasValidSignature(request, false, ignoreQuery);

    /// <summary>
    /// <c>hasCorrectSignature</c>: recomputes the HMAC over the URL as the client sent it (scheme, host, the raw path
    /// without a trailing slash, and the raw query without <c>signature</c> and the ignored names) and compares it with
    /// each key in fixed time.
    /// </summary>
    public bool HasCorrectSignature(Request request, bool absolute = true, IReadOnlyCollection<string>? ignoreQuery = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = WebRequests.PathInfoAndQuery(request);
        var question = target.IndexOf('?');
        var path = question >= 0 ? target[..question] : target;
        var query = question >= 0 ? target[(question + 1)..] : string.Empty;

        var url = absolute ? (RootFor(request) + path).TrimEnd('/') : "/" + path.Trim('/');
        // Laravel: explode('&', QUERY_STRING), reject signature and the ignored names, join('&'). Empty segments
        // ("a=1&&b=2") are kept, so the string is the one the signer saw.
        var kept = string.Join('&', query.Split('&').Where(parameter =>
        {
            var eq = parameter.IndexOf('=');
            var parameterName = eq >= 0 ? parameter[..eq] : parameter;
            return parameterName != "signature" && !(ignoreQuery?.Contains(parameterName) ?? false);
        }));
        var original = (url + "?" + kept).TrimEnd('?');

        var signatures = request.QueryValues("signature");
        if (signatures.Count != 1 || signatures[0] is not { } signature)
            return false;
        foreach (var candidate in key.All)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(original, candidate)), Encoding.UTF8.GetBytes(signature)))
                return true;
        }
        return false;
    }

    /// <summary><c>signatureHasNotExpired</c>: no <c>expires</c>, or one not in the past.</summary>
    public bool SignatureHasNotExpired(Request request)
    {
        var values = request.QueryValues("expires");
        if (values.Count == 0)
            return true;
        if (values.Count != 1 || values[0] is not { } expires)
            return false;
        // PHP: `$expires && now > $expires`. "" and "0" are falsy; a numeric string compares as a number.
        if (expires.Length == 0 || expires == "0")
            return true;
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        if (decimal.TryParse(expires, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
            return now <= numeric;
        return string.CompareOrdinal(now.ToString(CultureInfo.InvariantCulture), expires) <= 0;
    }

    // Laravel's route() for the signed URL, byte for byte (see LaravelRouteUrl), not UrlGenerator's stricter encoding.
    private string Url(Request? request, string name, IReadOnlyList<(string Name, string? Value)> parameters, bool absolute)
        => LaravelRouteUrl.Build(absolute ? RootFor(request) : "http://localhost", name, urls.Template(name), parameters, absolute);

    private string RootFor(Request? request)
    {
        if (Root is { Length: > 0 } root)
            return root.TrimEnd('/');
        if (request is null)
            throw new InvalidOperationException("An absolute signed URL needs the request, or UrlSigner.Root (APP_URL).");
        if (request.WebState is { Host: { Length: > 0 } host } state)
            return state.Scheme + "://" + host + request.BaseUrl();
        // M25: a trusted proxy's scheme and host (TrustProxies), else the connection's.
        var scheme = RequestUrlExtensions.OriginScheme(request);
        var requestHost = RequestUrlExtensions.OriginHost(request) ?? request.Raw?.Host.Value
                          ?? throw new InvalidOperationException("The request has no Host header; set UrlSigner.Root.");
        // The one root (Laravel's Request::root()): behind a path prefix it is part of what is signed and of what is
        // checked, so a URL signed under /app is valid only under /app.
        return scheme + "://" + requestHost + request.BaseUrl();
    }

    private static string Sign(string url, string appKey)
        => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(appKey), Encoding.UTF8.GetBytes(url)));
}

/// <summary>
/// Laravel's <c>ValidateSignature</c> (<c>signed</c>, <c>signed:relative</c>): 403 <c>Invalid signature.</c> unless the
/// request URL has a valid, unexpired signature. Query names in <paramref name="ignoreQuery"/> may be added to the
/// URL after signing (tracking parameters).
/// </summary>
public sealed class ValidateSignature(bool relative = false, params string[] ignoreQuery) : IMiddleware
{
    private static readonly Response Invalid = Response.Error("Invalid signature.", 403).Freeze();

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var signer = request.Services.GetService<UrlSigner>()
                     ?? throw new InvalidOperationException("The signed middleware needs services.AddSignedUrls().");
        return signer.HasValidSignature(request, !relative, ignoreQuery) ? next(request) : ValueTask.FromResult(Invalid);
    }
}

public static class SignedUrlServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="UrlSigner"/> (and the app key from <c>APP_KEY</c> unless one is registered).
    /// <paramref name="root"/> fixes the scheme and host of absolute URLs (<c>APP_URL</c>).
    /// </summary>
    public static IServiceCollection AddSignedUrls(this IServiceCollection services, string? root = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddAppKey();
        services.AddSingleton(sp => new UrlSigner(
            sp.GetRequiredService<UrlGenerator>(), sp.GetRequiredService<AppKey>(), sp.GetService<TimeProvider>()) { Root = root });
        return services;
    }
}
