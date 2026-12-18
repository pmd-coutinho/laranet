using System.Globalization;
using System.Text.RegularExpressions;
using LaraNet.Core.Configuration;
using LaraNet.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// Laravel's <c>config/cors.php</c>. Defaults are Laravel 12's: <c>api/*</c> and <c>sanctum/csrf-cookie</c>, every
/// method, origin and header, nothing exposed, max age 0, no credentials.
/// </summary>
public sealed class CorsOptions
{
    /// <summary><c>paths</c>: <c>Str::is</c> patterns on the path without its leading slash, or full-URL patterns.</summary>
    public IList<string> Paths { get; } = new List<string> { "api/*", "sanctum/csrf-cookie" };

    /// <summary><c>paths</c> keyed by host (<c>['api.example.com' =&gt; ['*']]</c>): used instead of <see cref="Paths"/> for that host.</summary>
    public IDictionary<string, IList<string>> PathsByHost { get; } = new Dictionary<string, IList<string>>(StringComparer.Ordinal);

    /// <summary><c>allowed_methods</c>.</summary>
    public IList<string> AllowedMethods { get; } = new List<string> { "*" };

    /// <summary><c>allowed_origins</c>: exact origins, <c>*</c>, or wildcards such as <c>https://*.example.com</c>.</summary>
    public IList<string> AllowedOrigins { get; } = new List<string> { "*" };

    /// <summary><c>allowed_origins_patterns</c>: PHP regular expressions with delimiters (<c>#^https://\w+\.example\.com$#</c>).</summary>
    public IList<string> AllowedOriginsPatterns { get; } = new List<string>();

    /// <summary><c>allowed_headers</c>.</summary>
    public IList<string> AllowedHeaders { get; } = new List<string> { "*" };

    /// <summary><c>exposed_headers</c>.</summary>
    public IList<string> ExposedHeaders { get; } = new List<string>();

    /// <summary><c>max_age</c>: seconds (Laravel's config default 0), or null to send no <c>Access-Control-Max-Age</c>.</summary>
    public int? MaxAge { get; set; } = 0;

    /// <summary><c>supports_credentials</c>.</summary>
    public bool SupportsCredentials { get; set; }

    /// <summary>Reads the <c>cors</c> configuration file over the defaults; keys it lacks keep their defaults.</summary>
    public static CorsOptions FromConfig(ConfigRepository? config)
    {
        var options = new CorsOptions();
        if (config is null)
            return options;
        if (config.Get("cors.paths") is { } paths)
        {
            options.Paths.Clear();
            switch (paths)
            {
                case IList<object?> list:
                    foreach (var item in list)
                    {
                        if (item is string s) options.Paths.Add(s);
                    }
                    break;
                case IDictionary<string, object?> byHost:
                    foreach (var (key, value) in byHost)
                    {
                        if (value is IList<object?> hostPaths)
                            options.PathsByHost[key] = hostPaths.OfType<string>().ToList();
                        else if (value is string s)
                            options.Paths.Add(s);
                    }
                    break;
            }
        }
        ReadList(config, "cors.allowed_methods", options.AllowedMethods);
        ReadList(config, "cors.allowed_origins", options.AllowedOrigins);
        ReadList(config, "cors.allowed_origins_patterns", options.AllowedOriginsPatterns);
        ReadList(config, "cors.allowed_headers", options.AllowedHeaders);
        ReadList(config, "cors.exposed_headers", options.ExposedHeaders);
        if (config.Has("cors.max_age"))
            options.MaxAge = config.Get("cors.max_age") switch
            {
                null => null,
                long l => (int)l,
                double d => (int)d,
                string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
                bool b => b ? 1 : 0,
                _ => 0,
            };
        if (config.Get("cors.supports_credentials") is { } credentials)
            options.SupportsCredentials = credentials is true or "true" or "1" or 1L;
        return options;
    }

    private static void ReadList(ConfigRepository config, string key, IList<string> target)
    {
        if (!config.Has(key))
            return;
        target.Clear();
        if (config.Get(key) is IList<object?> list)
        {
            foreach (var item in list)
            {
                if (item is string s) target.Add(s);
            }
        }
    }
}

/// <summary>
/// Laravel's <c>HandleCors</c> over a port of <c>fruitcake/php-cors</c>' <c>CorsService</c>. A request to one of the
/// configured paths gets the CORS headers; a preflight (<c>OPTIONS</c> with <c>Access-Control-Request-Method</c>) is
/// answered 204 here and never reaches the route.
/// </summary>
/// <remarks>
/// Security differences from php-cors: <c>allowed_origins</c> of <c>*</c> together with <c>supports_credentials</c> is
/// refused at startup (php-cors would reflect any origin with credentials); and a request whose origin is not allowed
/// gets no <c>Access-Control-Allow-*</c> header at all, also when exactly one origin is configured (php-cors then sends
/// that origin to everyone and leaves the refusal to the browser).
/// </remarks>
public sealed class HandleCors : IMiddleware
{
    private readonly string[] _paths;
    private readonly Dictionary<string, string[]> _pathsByHost;
    private readonly HashSet<string> _origins;
    private readonly Regex[] _originPatterns;
    private readonly bool _allowAllOrigins;
    private readonly bool _allowAllMethods;
    private readonly bool _allowAllHeaders;
    private readonly string _allowMethods;
    private readonly string _allowHeaders;
    private readonly string? _exposeHeaders;
    private readonly string? _maxAge;
    private readonly bool _credentials;
    private readonly Func<Request, bool>[] _skipWhen;

    public HandleCors() : this(new CorsOptions())
    {
    }

    public HandleCors(CorsOptions options, IEnumerable<Func<Request, bool>>? skipWhen = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _paths = options.Paths.Select(static p => p == "/" ? p : p.Trim('/')).ToArray();
        _pathsByHost = options.PathsByHost.ToDictionary(static p => p.Key, static p => p.Value.Select(static v => v == "/" ? v : v.Trim('/')).ToArray(), StringComparer.Ordinal);
        _allowAllOrigins = options.AllowedOrigins.Contains("*");
        _allowAllMethods = options.AllowedMethods.Contains("*");
        _allowAllHeaders = options.AllowedHeaders.Contains("*");
        _credentials = options.SupportsCredentials;
        if (_allowAllOrigins && _credentials)
            throw new InvalidOperationException(
                "cors: allowed_origins '*' with supports_credentials true would let every site make credentialed requests (php-cors reflects any origin). List the origins, or use allowed_origins_patterns.");
        _origins = new HashSet<string>(options.AllowedOrigins.Where(static o => o != "*"), StringComparer.Ordinal);
        var patterns = new List<Regex>();
        foreach (var pattern in options.AllowedOriginsPatterns)
        {
            if (!PcreSyntax.TryConvert(pattern, out var converted, out var regexOptions, out var error))
                throw new InvalidOperationException($"cors: allowed_origins_patterns entry '{pattern}' is not a valid PHP regular expression: {error}");
            patterns.Add(new Regex(converted, regexOptions, TimeSpan.FromMilliseconds(50)));
        }
        if (!_allowAllOrigins)
        {
            // php-cors: an origin with '*' becomes '#^' . preg_quote(...) with \* as .* . '\z#u'.
            foreach (var origin in options.AllowedOrigins.Where(static o => o.Contains('*')))
                patterns.Add(new Regex("^" + Regex.Escape(origin).Replace("\\*", ".*", StringComparison.Ordinal) + "\\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)));
        }
        _originPatterns = [.. patterns];
        _allowMethods = string.Join(", ", options.AllowedMethods.Select(static m => m.ToUpperInvariant()));
        _allowHeaders = string.Join(", ", options.AllowedHeaders.Select(static h => h.ToLowerInvariant()));
        _exposeHeaders = options.ExposedHeaders.Count > 0 ? string.Join(", ", options.ExposedHeaders) : null;
        _maxAge = options.MaxAge?.ToString(CultureInfo.InvariantCulture);
        _skipWhen = [.. skipWhen ?? []];
    }

    /// <summary>Built from the <c>cors</c> configuration (<see cref="CorsOptions.FromConfig"/>).</summary>
    internal static HandleCors FromServices(IServiceProvider services, IEnumerable<Func<Request, bool>>? skipWhen = null)
        => new(services.GetService<CorsOptions>() ?? CorsOptions.FromConfig(services.GetService<ConfigRepository>()), skipWhen);

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        foreach (var skip in _skipWhen)
        {
            if (skip(request))
                return next(request);
        }
        if (!HasMatchingPath(request))
            return next(request);

        if (request.Method == "OPTIONS" && request.Header("Access-Control-Request-Method") is not null)
            return new(Vary(AddPreflightHeaders(Response.Empty(204), request), "Access-Control-Request-Method"));

        ValueTask<Response> pending;
        try
        {
            pending = next(request);
        }
        catch (Exception error) when (!IsClientAbort(request, error))
        {
            return RenderErrorAsync(request, error);
        }
        return pending.IsCompletedSuccessfully ? new(AfterActual(request, pending.Result)) : AwaitActualAsync(request, pending);
    }

    private async ValueTask<Response> AwaitActualAsync(Request request, ValueTask<Response> pending)
    {
        Response response;
        try
        {
            response = await pending.ConfigureAwait(false);
        }
        catch (Exception error) when (!IsClientAbort(request, error))
        {
            return await RenderErrorAsync(request, error).ConfigureAwait(false);
        }
        return AfterActual(request, response);
    }

    /// <summary>
    /// Laravel's routing pipeline renders an exception inside each stage (<c>Pipeline::handleException</c>), so an
    /// error response (a 500, <c>abort(404)</c>, a 422, a 413) still passes back through <c>HandleCors</c> and carries
    /// its headers: a browser on an allowed origin can read the error. The exception is reported and rendered here by
    /// the application's exception handler, exactly as the kernel would, and then decorated.
    /// </summary>
    private async ValueTask<Response> RenderErrorAsync(Request request, Exception error)
    {
        var rendered = await Exceptions.ExceptionHandler.Current.HandleAsync(
            request, error, web: false, request.Services?.GetService<ILogger<HttpKernel>>(), "Unhandled request failure {CorrelationId}").ConfigureAwait(false);
        return AfterActual(request, rendered);
    }

    // A client that went away gets nothing rendered: the kernel answers it (499) as before.
    private static bool IsClientAbort(Request request, Exception error)
        => error is OperationCanceledException && request.Aborted.IsCancellationRequested;

    private Response AfterActual(Request request, Response response)
    {
        if (request.Method == "OPTIONS")
            response = Vary(response, "Access-Control-Request-Method");
        return AddActualHeaders(response, request);
    }

    /// <summary><c>hasMatchingPath</c>: the host's paths, else the plain ones, against the path or the full URL.</summary>
    internal bool HasMatchingPath(Request request)
    {
        var paths = _paths;
        if (_pathsByHost.Count > 0)
        {
            string? host = null;
            try
            {
                host = request.Host();
            }
            catch (Exceptions.NotFoundHttpException)
            {
            }
            if (host is not null && _pathsByHost.TryGetValue(host, out var hostPaths))
                paths = hostPaths;
        }
        if (paths.Length == 0)
            return false;
        // $request->is($path): Str::is on the decoded path without its slashes, "/" for the root.
        var path = request.Path.AsSpan().Trim('/');
        if (path.Length == 0)
            path = "/";
        string? fullUrl = null;
        foreach (var pattern in paths)
        {
            if (Validation.Internal.WildcardKey.Glob(pattern.AsSpan(), path))
                return true;
            if (pattern.Contains("://", StringComparison.Ordinal))
            {
                fullUrl ??= RequestUrlExtensions.OriginScheme(request) + "://" + RequestUrlExtensions.OriginHost(request) + request.Path +
                            (request.RawQueryString is { Length: > 0 } query ? "?" + query : string.Empty);
                if (Validation.Internal.WildcardKey.Glob(pattern, fullUrl))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The origin to allow for this request, or null: <c>*</c> for any origin without credentials; the request's own
    /// <c>Origin</c> when it is one of the allowed origins or matches a pattern. Never a configured origin the
    /// request did not send.
    /// </summary>
    private string? AllowedOrigin(Request request, out bool varies)
    {
        varies = false;
        if (_allowAllOrigins)
            return "*";
        varies = true;
        if (request.Header("Origin") is not { } origin)
            return null;
        if (_origins.Contains(origin))
            return origin;
        foreach (var pattern in _originPatterns)
        {
            try
            {
                if (pattern.IsMatch(origin))
                    return origin;
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }
        return null;
    }

    private Response AddPreflightHeaders(Response response, Request request)
    {
        var origin = AllowedOrigin(request, out var varies);
        if (varies)
            response = Vary(response, "Origin");
        if (origin is null)
            return response;
        response = response.WithHeader("Access-Control-Allow-Origin", origin);
        if (_credentials)
            response = response.WithHeader("Access-Control-Allow-Credentials", "true");
        if (_allowAllMethods)
        {
            response = response.WithHeader("Access-Control-Allow-Methods", (request.Header("Access-Control-Request-Method") ?? string.Empty).ToUpperInvariant());
            response = Vary(response, "Access-Control-Request-Method");
        }
        else
        {
            response = response.WithHeader("Access-Control-Allow-Methods", _allowMethods);
        }
        if (_allowAllHeaders)
        {
            response = response.WithHeader("Access-Control-Allow-Headers", request.Header("Access-Control-Request-Headers") ?? string.Empty);
            response = Vary(response, "Access-Control-Request-Headers");
        }
        else
        {
            response = response.WithHeader("Access-Control-Allow-Headers", _allowHeaders);
        }
        if (_maxAge is not null)
            response = response.WithHeader("Access-Control-Max-Age", _maxAge);
        return response;
    }

    private Response AddActualHeaders(Response response, Request request)
    {
        var origin = AllowedOrigin(request, out var varies);
        if (varies)
            response = Vary(response, "Origin");
        if (origin is null)
            return response;
        response = response.WithHeader("Access-Control-Allow-Origin", origin);
        if (_credentials)
            response = response.WithHeader("Access-Control-Allow-Credentials", "true");
        if (_exposeHeaders is not null)
            response = response.WithHeader("Access-Control-Expose-Headers", _exposeHeaders);
        return response;
    }

    /// <summary><c>CorsService::varyHeader</c>: appends <paramref name="header"/> to <c>Vary</c> unless it is there.</summary>
    internal static Response Vary(Response response, string header)
    {
        var vary = response.GetHeader("Vary");
        if (string.IsNullOrEmpty(vary))
            return response.WithHeader("Vary", header);
        foreach (var part in vary.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part == header)
                return response;
        }
        return response.WithHeader("Vary", vary + ", " + header);
    }
}
