using System.Text;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace LaraNet.Core.Web;

/// <summary>
/// Builds URLs from named routes (Laravel's <c>route()</c>). Name a route with <c>.Name("posts.edit")</c> when
/// mapping it. Template values are percent-encoded; values the template does not use become the query string.
/// </summary>
public sealed class UrlGenerator
{
    private readonly IRouter _router;
    private Dictionary<string, RouteEndpoint>? _byName;

    public UrlGenerator(IRouter router) => _router = router;

    /// <summary>True when a route has this name.</summary>
    public bool Has(string name) => Names.ContainsKey(name);

    /// <summary>The path of the named route, for example <c>/posts/my-draft/edit</c>.</summary>
    public string Route(string name, params (string Name, string? Value)[] values)
    {
        // Laravel's RouteNotFoundException message ("Route [x] not defined."), then how to fix it.
        if (!Names.TryGetValue(name, out var endpoint))
            throw new InvalidOperationException($"Route [{name}] not defined. Name it with .Name(\"{name}\") where it is mapped.");

        var used = new bool[values.Length];
        var path = new StringBuilder(endpoint.Template.Length + 16);
        var template = endpoint.Template.AsSpan();
        while (template.Length > 0)
        {
            var open = template.IndexOf('{');
            if (open < 0)
            {
                path.Append(template);
                break;
            }
            path.Append(template[..open]);
            var close = template[open..].IndexOf('}') + open;
            var parameter = template[(open + 1)..close];
            var optional = parameter.EndsWith("?");
            parameter = parameter.TrimEnd('?');
            var colon = parameter.IndexOf(':');
            var key = (colon >= 0 ? parameter[..colon] : parameter).ToString();
            var index = Array.FindIndex(values, v => string.Equals(v.Name, key, StringComparison.Ordinal));
            if (optional && (index < 0 || string.IsNullOrEmpty(values[index].Value)))
            {
                if (index >= 0) used[index] = true;
                if (path.Length > 1 && path[^1] == '/') path.Length--;
                template = template[(close + 1)..];
                continue;
            }
            if (index < 0 || string.IsNullOrEmpty(values[index].Value))
                throw new InvalidOperationException($"Route '{name}' ({endpoint.Template}) needs a value for '{key}'.");
            used[index] = true;
            // A path segment that is "." or ".." (or %2E, %2E%2E: URL parsers decode those as dots too) is removed by
            // the browser with the segment before it, so the link would go to another route.
            if (values[index].Value is "." or "..")
                throw new ArgumentException($"Route '{name}' ({endpoint.Template}): '{key}' is \"{values[index].Value}\", a dot segment that browsers remove from a URL path.", nameof(values));
            path.Append(Uri.EscapeDataString(values[index].Value!));
            template = template[(close + 1)..];
        }

        var separator = '?';
        for (var i = 0; i < values.Length; i++)
        {
            if (used[i] || values[i].Value is null)
                continue;
            path.Append(separator).Append(Uri.EscapeDataString(values[i].Name)).Append('=').Append(Uri.EscapeDataString(values[i].Value!));
            separator = '&';
        }
        return path.ToString();
    }

    /// <summary>
    /// The named route's path behind the request's base path (<see cref="RequestRootExtensions.BaseUrl"/>: a trusted
    /// <c>X-Forwarded-Prefix</c> and <c>UsePathBase</c>), the form a browser can follow. Laravel's <c>route()</c>
    /// returns the absolute URL, root included; <see cref="AbsoluteRoute"/> does that too.
    /// </summary>
    public string Route(Request request, string name, params (string Name, string? Value)[] values)
        => request.BaseUrl() + Route(name, values);

    /// <summary>Laravel's <c>route($name, $parameters)</c>: the request's root (<see cref="RequestRootExtensions.Root"/>) and the route's path.</summary>
    public string AbsoluteRoute(Request request, string name, params (string Name, string? Value)[] values)
        => request.Root() + Route(name, values);

    /// <summary>
    /// Laravel's <c>url($path)</c> without the scheme and host: <paramref name="path"/> behind the request's base path.
    /// </summary>
    public static string Url(Request request, string path)
        => request.BaseUrl() + (path.StartsWith('/') ? path : "/" + path);

    /// <summary>The template of the named route (M17: signed URLs build Laravel's exact URL from it).</summary>
    internal string Template(string name)
        => Names.TryGetValue(name, out var endpoint) ? endpoint.Template
            : throw new InvalidOperationException($"Route [{name}] not defined. Name it with .Name(\"{name}\") where it is mapped.");

    private Dictionary<string, RouteEndpoint> Names => _byName ??= Build(_router.Endpoints);

    /// <summary>The named routes. Throws when two routes share a name.</summary>
    internal static Dictionary<string, RouteEndpoint> Build(IReadOnlyList<RouteEndpoint> endpoints)
    {
        var names = new Dictionary<string, RouteEndpoint>(StringComparer.Ordinal);
        foreach (var endpoint in endpoints)
        {
            if (endpoint.Name is not { } name)
                continue;
            if (names.TryGetValue(name, out var other) && (other.Template != endpoint.Template || other.Handler != endpoint.Handler || other.Method == endpoint.Method))
                throw new InvalidOperationException(
                    $"Two routes are named '{name}': {other.Method} {other.Template} and {endpoint.Method} {endpoint.Template}. Route names must be unique.");
            names[name] = endpoint;
        }
        return names;
    }
}
