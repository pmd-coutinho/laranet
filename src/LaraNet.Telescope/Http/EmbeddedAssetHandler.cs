using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Web;

namespace LaraNet.Telescope.Http;

/// <summary>
/// Serves pre-built Vue 3 + Inertia v3 dashboard assets embedded in <c>LaraNet.Telescope.dll</c>.
/// Uses a strict allowlist of embedded resource names (path traversal is impossible) with ETag caching.
/// </summary>
public sealed class EmbeddedAssetHandler
{
    private const string ResourcePrefix = "laranet/telescope/dist/";

    private readonly Dictionary<string, (byte[] Bytes, string ContentType, string ETag)> _assets = new(StringComparer.Ordinal);
    private readonly string _entryJs = "telescope.js";
    private readonly string? _entryCss = "telescope.css";
    private readonly string _version;

    public EmbeddedAssetHandler()
    {
        var assembly = typeof(EmbeddedAssetHandler).Assembly;
        using var versionHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var resourceName in assembly.GetManifestResourceNames().OrderBy(static n => n, StringComparer.Ordinal))
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                continue;

            var relPath = resourceName[ResourcePrefix.Length..].Replace('\\', '/');
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
                continue;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];
            var etag = $"\"{hash}\"";
            _assets[relPath] = (bytes, MimeType(relPath), etag);
            versionHash.AppendData(bytes);

            if (relPath.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && relPath.Contains("telescope", StringComparison.OrdinalIgnoreCase))
                _entryJs = relPath;
            else if (relPath.EndsWith(".css", StringComparison.OrdinalIgnoreCase) && relPath.Contains("telescope", StringComparison.OrdinalIgnoreCase))
                _entryCss = relPath;
        }

        _version = Convert.ToHexStringLower(versionHash.GetHashAndReset())[..12];
    }

    public string AssetVersion => _version;

    public bool HasAssets => _assets.Count > 0;

    public Response Serve(Request request, string file)
    {
        var normalized = file.TrimStart('/').Replace('\\', '/');
        if (!_assets.TryGetValue(normalized, out var asset))
            return Response.NotFound("Asset not found");

        var ifNoneMatch = request.Header("If-None-Match");
        if (!string.IsNullOrEmpty(ifNoneMatch) && string.Equals(ifNoneMatch, asset.ETag, StringComparison.Ordinal))
            return Response.Empty(304).WithHeader("ETag", asset.ETag);

        return Response.Utf8(asset.Bytes, asset.ContentType, 200)
            .WithHeader("ETag", asset.ETag)
            .WithHeader("Cache-Control", "public, max-age=31536000, immutable")
            .WithHeader("X-Content-Type-Options", "nosniff");
    }

    /// <summary>
    /// Isolated Inertia root HTML view for Telescope. Uses package-embedded assets only (zero CDN)
    /// and never interferes with the host application's <see cref="InertiaOptions.RootView"/>.
    /// </summary>
    public Response RenderRootView(Request request, InertiaRootModel model, TelescopeOptions options)
    {
        var prefix = "/" + options.Path.Trim('/');
        var nonceAttr = string.IsNullOrEmpty(options.CspNonce) ? string.Empty : $" nonce=\"{Html.Encode(options.CspNonce)}\"";
        var scriptJson = model.Page.ToScriptJson();
        var csrfToken = request.IsWeb() ? Html.Encode(request.Session().Token) : string.Empty;
        var darkClass = options.NightMode ? " class=\"dark\"" : string.Empty;

        var cssTag = _entryCss is not null && _assets.ContainsKey(_entryCss)
            ? $"<link rel=\"stylesheet\" href=\"{Html.Encode(prefix)}/assets/{Html.Encode(_entryCss)}\"{nonceAttr}>"
            : string.Empty;

        var jsTag = _assets.ContainsKey(_entryJs)
            ? $"<script type=\"module\" src=\"{Html.Encode(prefix)}/assets/{Html.Encode(_entryJs)}\"{nonceAttr}></script>"
            : string.Empty;

        var html = $"""
            <!DOCTYPE html>
            <html lang="en"{darkClass}>
            <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="csrf-token" content="{csrfToken}">
                <title>Telescope — LaraNet</title>
                {cssTag}
            </head>
            <body>
                <script data-page="app" type="application/json"{nonceAttr}>{scriptJson}</script>
                <div id="app"></div>
                {jsTag}
            </body>
            </html>
            """;

        return Response.Html(html, 200)
            .WithHeader("X-Content-Type-Options", "nosniff");
    }

    private static string MimeType(string path)
    {
        if (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) return "application/javascript; charset=utf-8";
        if (path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) return "text/css; charset=utf-8";
        if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return "image/svg+xml";
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return "application/json; charset=utf-8";
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return "image/png";
        return "application/octet-stream";
    }
}
