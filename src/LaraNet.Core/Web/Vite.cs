using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;

namespace LaraNet.Core.Web;

/// <summary>One entry of Vite's <c>.vite/manifest.json</c>.</summary>
public sealed class ViteChunk
{
    [JsonPropertyName("file")] public string File { get; set; } = string.Empty;
    [JsonPropertyName("src")] public string? Src { get; set; }
    [JsonPropertyName("isEntry")] public bool IsEntry { get; set; }
    [JsonPropertyName("css")] public string[]? Css { get; set; }
    [JsonPropertyName("imports")] public string[]? Imports { get; set; }
}

/// <summary>Settings for <see cref="Vite"/>, following laravel-vite-plugin's layout.</summary>
public sealed class ViteOptions
{
    /// <summary>The public directory, Laravel's <c>public/</c>.</summary>
    public required string PublicPath { get; init; }

    /// <summary>The build directory under <see cref="PublicPath"/>. Default <c>build</c>.</summary>
    public string BuildDirectory { get; init; } = "build";

    /// <summary>
    /// The Vite dev server, for example <c>http://localhost:5173</c>. When null, a <c>public/hot</c> file (written by
    /// laravel-vite-plugin while <c>vite dev</c> runs) supplies it. With neither, production assets are used.
    /// </summary>
    public string? DevServerUrl { get; init; }

    /// <summary>
    /// Host names (without port) whose requests <see cref="ViteDevProxy"/> forwards. Empty, the default, means loopback
    /// only (<c>localhost</c>, <c>127.0.0.1</c>, <c>[::1]</c>), matching Vite's own <c>server.allowedHosts</c>: the proxy
    /// sends its own <c>Host</c>, so Vite's DNS-rebinding check cannot see the browser's.
    /// </summary>
    public IList<string> ProxyAllowedHosts { get; init; } = new List<string>();

    /// <summary>
    /// Lets <see cref="ViteDevProxy"/> serve clients on other machines. False, the default, proxies only connections
    /// from a loopback address: a client on the network can send any <c>Host</c> header, so the host list alone is
    /// not an access control. Turn it on only for a deliberate setup, such as a dev container reached from the host.
    /// </summary>
    public bool ProxyAllowRemoteClients { get; init; }

    /// <summary>
    /// How long a proxied HMR WebSocket may stay open with no traffic either way before <see cref="ViteHmrProxy"/>
    /// closes it. Default one hour; null for no limit. Vite's client reloads the page when its socket closes.
    /// </summary>
    public TimeSpan? HmrIdleTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>The longest a proxied HMR WebSocket stays open. Default twelve hours; null for no limit.</summary>
    public TimeSpan? HmrMaxLifetime { get; init; } = TimeSpan.FromHours(12);
}

/// <summary>
/// Asset tags for Vite (Blade's <c>@vite</c>). In production it reads the manifest and emits the entry's script,
/// its CSS and <c>modulepreload</c> links for its imports. In development it emits same-origin tags for
/// <c>/@vite/client</c> and the entry, which <see cref="ViteDevProxy"/> forwards to the dev server.
/// </summary>
public sealed class Vite(ViteOptions options)
{
    private Dictionary<string, ViteChunk>? _manifest;
    private DateTime _manifestWrite;
    private readonly object _gate = new();

    /// <summary>The settings this instance was built with (the dev proxy reads its host rules from here).</summary>
    public ViteOptions Options => options;

    /// <summary>The dev server URL when development mode is on, otherwise null.</summary>
    public string? DevServerUrl
    {
        get
        {
            if (options.DevServerUrl is { Length: > 0 } configured)
                return configured.TrimEnd('/');
            var hot = Path.Combine(options.PublicPath, "hot");
            return File.Exists(hot) ? File.ReadAllText(hot).Trim().TrimEnd('/') : null;
        }
    }

    /// <summary>The build's manifest, <c>{PublicPath}/{BuildDirectory}/.vite/manifest.json</c> (M11 hashes it for the Inertia asset version).</summary>
    public string ManifestPath => Path.Combine(options.PublicPath, options.BuildDirectory, ".vite", "manifest.json");

    /// <summary>The HTML tags for <paramref name="entries"/>, such as <c>resources/js/app.ts</c>.</summary>
    public string Tags(params string[] entries) => TagsBehind(string.Empty, entries);

    /// <summary>
    /// The HTML tags for <paramref name="entries"/>, with <paramref name="basePath"/> (the request's
    /// <see cref="Http.RequestRootExtensions.BaseUrl"/>) in front of every same-origin URL, as Laravel's <c>asset()</c> has
    /// the root.  The path in front is the proxy's or <c>UsePathBase</c>'s, which has taken it off before the dev proxy or a route sees the request.
    /// </summary>
    public string TagsBehind(string basePath, string[] entries)
    {
        var html = new StringBuilder();
        if (DevServerUrl is not null)
        {
            html.Append("<script type=\"module\" src=\"").Append(Html.Encode(basePath)).Append("/@vite/client\"></script>");
            foreach (var entry in entries)
            {
                // A stylesheet entry is a <link> in both modes, as in Laravel (Vite serves it as CSS to a link).
                var url = Html.Encode(basePath) + "/" + Html.Encode(entry.TrimStart('/'));
                html.Append(IsStylesheet(entry) ? $"<link rel=\"stylesheet\" href=\"{url}\">" : $"<script type=\"module\" src=\"{url}\"></script>");
            }
            return html.ToString();
        }

        var manifest = Manifest();
        var preloaded = new HashSet<string>(StringComparer.Ordinal);
        var styled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!manifest.TryGetValue(entry, out var chunk))
                throw new InvalidOperationException($"'{entry}' is not in the Vite manifest. Run the Vite build, or add it to the build's input.");
            if (IsStylesheet(chunk.File))
            {
                if (styled.Add(chunk.File))
                    html.Append("<link rel=\"stylesheet\" href=\"").Append(Html.Encode(basePath + Asset(chunk.File))).Append("\">");
                continue;
            }
            AppendCss(html, basePath, manifest, chunk, styled, []);
            foreach (var import in chunk.Imports ?? [])
                AppendPreload(html, basePath, manifest, import, preloaded);
            html.Append("<script type=\"module\" src=\"").Append(Html.Encode(basePath + Asset(chunk.File))).Append("\"></script>");
        }
        return html.ToString();
    }

    private static readonly string[] StylesheetExtensions = [".css", ".less", ".sass", ".scss", ".styl", ".stylus", ".pcss", ".postcss"];

    /// <summary>Laravel's <c>isCssPath</c>: the stylesheet extensions Vite compiles to CSS.</summary>
    private static bool IsStylesheet(string path)
    {
        var query = path.AsSpan();
        if (query.IndexOfAny('?', '#') is >= 0 and var end)
            query = query[..end];
        // Case-insensitive: Laravel's pattern is /\.(css|less|sass|scss|styl|stylus|pcss|postcss)$/ and a file named
        // App.CSS is still a stylesheet that a <script> tag would not load.
        var extension = Path.GetExtension(query);
        foreach (var known in StylesheetExtensions)
        {
            if (extension.Equals(known, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>The public URL of a built file, for example <c>/build/assets/app-4ed993c7.js</c>.</summary>
    public string Asset(string file) => "/" + options.BuildDirectory.Trim('/') + "/" + file.TrimStart('/');

    private void AppendCss(StringBuilder html, string basePath, Dictionary<string, ViteChunk> manifest, ViteChunk chunk, HashSet<string> styled, HashSet<string> visited)
    {
        foreach (var css in chunk.Css ?? [])
        {
            if (styled.Add(css))
                html.Append("<link rel=\"stylesheet\" href=\"").Append(Html.Encode(basePath + Asset(css))).Append("\">");
        }
        foreach (var import in chunk.Imports ?? [])
        {
            if (visited.Add(import) && manifest.TryGetValue(import, out var imported))
                AppendCss(html, basePath, manifest, imported, styled, visited);
        }
    }

    private void AppendPreload(StringBuilder html, string basePath, Dictionary<string, ViteChunk> manifest, string key, HashSet<string> preloaded)
    {
        if (!manifest.TryGetValue(key, out var chunk) || !preloaded.Add(chunk.File))
            return;
        html.Append("<link rel=\"modulepreload\" href=\"").Append(Html.Encode(basePath + Asset(chunk.File))).Append("\">");
        foreach (var import in chunk.Imports ?? [])
            AppendPreload(html, basePath, manifest, import, preloaded);
    }

    /// <summary>The manifest, read again when the file changes (a new build while the app runs).</summary>
    private Dictionary<string, ViteChunk> Manifest()
    {
        var path = ManifestPath;
        var write = File.GetLastWriteTimeUtc(path);
        lock (_gate)
        {
            if (_manifest is not null && write == _manifestWrite)
                return _manifest;
            if (!File.Exists(path))
                throw new InvalidOperationException($"The Vite manifest was not found at {path}. Run the Vite build, or start the dev server.");
            using var stream = File.OpenRead(path);
            _manifest = JsonSerializer.Deserialize(stream, WebJsonContext.Default.DictionaryStringViteChunk) ?? new();
            _manifestWrite = write;
            return _manifest;
        }
    }
}

/// <summary>
/// Development only: forwards GET requests for Vite's own paths (<c>/@vite/</c>, <c>/@id/</c>, <c>/@fs/</c>,
/// <c>/node_modules/</c>, <c>/resources/</c>) to the dev server, so pages and their assets share one origin.
/// Inactive unless <see cref="Vite.DevServerUrl"/> is set; a <c>public/hot</c> file left in a deployment turns it on,
/// so never ship one. Only connections from a loopback address (unless <see cref="ViteOptions.ProxyAllowRemoteClients"/>)
/// addressed to an allowed host (<see cref="ViteOptions.ProxyAllowedHosts"/>,
/// loopback by default) are forwarded. The path is forwarded still percent-encoded; a path whose decoded form holds
/// <c>?</c> or <c>#</c> is refused, so <c>%3F</c> cannot smuggle a query (Vite's <c>?raw</c> file-access bypasses).
/// Hot module replacement's WebSocket is not proxied: the Vite client connects to the dev server directly (set
/// <c>server.hmr</c> in the Vite config).
/// </summary>
public sealed class ViteDevProxy(Vite vite, HttpClient client, ViteOptions? options = null) : IUnmatchedRequestHandler
{
    private static readonly string[] Prefixes = ["/@vite/", "/@id/", "/@fs/", "/node_modules/", "/resources/", "/@react-refresh"];
    private static readonly Response Refused = Response.Error("This path cannot be proxied to the Vite dev server.", 400).Freeze();

    public async ValueTask<Response?> TryHandleAsync(Request request)
    {
        if (request.Method != "GET" || !IsVitePath(request.Path) || !IsAllowedHost(request) || vite.DevServerUrl is not { } server)
            return null;
        if (request.Path.AsSpan().IndexOfAny('?', '#') >= 0)
            return Refused;

        var path = request.Raw is { } raw ? raw.Path.ToUriComponent() : request.Path;
        var target = server + path + (request.Raw?.QueryString.Value ?? string.Empty);
        using var outgoing = new HttpRequestMessage(HttpMethod.Get, target);
        if (request.Header("Accept") is { } accept)
            outgoing.Headers.TryAddWithoutValidation("Accept", accept);

        HttpResponseMessage upstream;
        try
        {
            upstream = await client.SendAsync(outgoing, HttpCompletionOption.ResponseContentRead, request.Aborted).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Response.Error("The Vite dev server is not reachable at " + server + ".", 502);
        }

        using (upstream)
        {
            var body = await upstream.Content.ReadAsByteArrayAsync(request.Aborted).ConfigureAwait(false);
            var contentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var response = Response.Utf8(body, contentType, (int)upstream.StatusCode);
            if (upstream.Headers.ETag is { } etag)
                response = response.WithHeader("ETag", etag.ToString());
            return response.WithHeader("Cache-Control", "no-cache");
        }
    }

    private bool IsAllowedHost(Request request)
    {
        // The peer first: a machine on the network can claim Host: localhost.
        if (!IsAllowedPeer(request))
            return false;
        var host = request.Raw?.Host.Host ?? HostName(request.Header("Host"));
        if (string.IsNullOrEmpty(host))
            return false;
        if ((options ?? vite.Options) is { ProxyAllowedHosts.Count: > 0 } configured)
            return configured.ProxyAllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase);
        return host is "localhost" or "127.0.0.1" or "[::1]" or "::1" ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedPeer(Request request)
    {
        if ((options ?? vite.Options) is { ProxyAllowRemoteClients: true } || request.Raw is not { } raw)
            return true; // configured, or an in-process kernel call with no connection
        return raw.HttpContext.Connection.RemoteIpAddress is { } remote &&
               System.Net.IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);
    }

    private static string? HostName(string? hostHeader)
    {
        if (string.IsNullOrEmpty(hostHeader))
            return null;
        if (hostHeader[0] == '[')
            return hostHeader.IndexOf(']') is var end and > 0 ? hostHeader[..(end + 1)] : hostHeader;
        var colon = hostHeader.IndexOf(':');
        return colon >= 0 ? hostHeader[..colon] : hostHeader;
    }

    private static bool IsVitePath(string path)
    {
        foreach (var prefix in Prefixes)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
