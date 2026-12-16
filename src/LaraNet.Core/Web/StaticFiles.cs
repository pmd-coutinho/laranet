using System.Globalization;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;

namespace LaraNet.Core.Web;

/// <summary>
/// Handles a request no route matched. The kernel asks each registered handler in order; the first non-null
/// response wins. Matched routes, API routes included, never reach these handlers.
/// </summary>
public interface IUnmatchedRequestHandler
{
    ValueTask<Response?> TryHandleAsync(Request request);
}

/// <summary>Settings for <see cref="StaticFileHandler"/>.</summary>
public sealed class StaticFileOptions
{
    /// <summary>The directory served at the site root, Laravel's <c>public/</c>.</summary>
    public required string Root { get; init; }

    /// <summary>
    /// URL prefixes whose files have content hashes in their names (Vite's <c>/build/assets/</c>): cached for a year
    /// as <c>immutable</c>. Everything else is revalidated with its ETag on each use.
    /// </summary>
    public IList<string> ImmutablePrefixes { get; } = new List<string> { "/build/assets/" };
}

/// <summary>
/// Serves files from <see cref="StaticFileOptions.Root"/> for GET and HEAD requests that match no route. Sends a
/// strong ETag and Last-Modified, answers <c>If-None-Match</c> with 304, and serves a precompressed <c>.br</c> or
/// <c>.gz</c> sibling when the client accepts it (with <c>Vary: Accept-Encoding</c>). Never serves a path segment
/// starting with a dot, a file outside the root, or a file type it cannot name. Content types come from
/// ASP.NET Core's <see cref="FileExtensionContentTypeProvider"/>.
/// </summary>
public sealed class StaticFileHandler : IUnmatchedRequestHandler
{
    private const string ImmutableCache = "public, max-age=31536000, immutable";
    private const string RevalidateCache = "public, max-age=0, must-revalidate";
    private readonly string _root;
    private readonly StaticFileOptions _options;
    private readonly FileExtensionContentTypeProvider _types = new();

    public StaticFileHandler(StaticFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root)) + Path.DirectorySeparatorChar;
    }

    public ValueTask<Response?> TryHandleAsync(Request request)
    {
        if (request.Method is not ("GET" or "HEAD") || ResolveFile(request.Path) is not { } file ||
            !_types.TryGetContentType(file.FullName, out var contentType))
            return ValueTask.FromResult<Response?>(null);

        // Prefer Brotli, then gzip, when the client accepts it and a precompressed sibling exists.
        var accept = request.Header("Accept-Encoding");
        var (served, encoding) = (file, (string?)null);
        var hasVariant = false;
        foreach (var (extension, name) in Encodings)
        {
            var variant = new FileInfo(file.FullName + extension);
            if (!variant.Exists)
                continue;
            hasVariant = true;
            if (encoding is null && AcceptsEncoding(accept, name))
                (served, encoding) = (variant, name);
        }

        var etag = $"\"{served.Length.ToString("x", CultureInfo.InvariantCulture)}-{served.LastWriteTimeUtc.Ticks.ToString("x", CultureInfo.InvariantCulture)}\"";
        var cache = IsImmutable(request.Path) ? ImmutableCache : RevalidateCache;
        var lastModified = served.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture);

        Response response;
        if (IfNoneMatch(request.Header("If-None-Match"), etag))
        {
            response = Response.Empty(304);
        }
        else
        {
            var path = served.FullName;
            var length = served.Length;
            var head = request.Method == "HEAD";
            response = Response.Custom(200, contentType, (http, ct) =>
            {
                http.ContentLength = length;
                return head ? Task.CompletedTask : http.SendFileAsync(path, 0, length, ct);
            });
            if (encoding is not null)
                response = response.WithHeader("Content-Encoding", encoding);
        }

        response = response.WithHeader("ETag", etag).WithHeader("Cache-Control", cache).WithHeader("Last-Modified", lastModified);
        if (hasVariant)
            response = response.WithHeader("Vary", "Accept-Encoding");
        return ValueTask.FromResult<Response?>(response);
    }

    private static readonly (string Extension, string Name)[] Encodings = [(".br", "br"), (".gz", "gzip")];

    private FileInfo? ResolveFile(string path)
    {
        if (path.Length < 2 || path[0] != '/' || path.Contains('\\') || path.Contains('\0') || path.Contains("//", StringComparison.Ordinal))
            return null;
        foreach (var segment in path.AsSpan(1).Split('/'))
        {
            // No "..", no hidden files (.env, .git, .vite/manifest.json).
            if (path.AsSpan(1)[segment] is { Length: > 0 } part && part[0] == '.')
                return null;
        }

        var full = Path.GetFullPath(Path.Combine(_root, path[1..]));
        if (!full.StartsWith(_root, StringComparison.Ordinal))
            return null;
        var file = new FileInfo(full);
        // A precompressed file is served only as the variant of its original.
        return file.Exists && !full.EndsWith(".br", StringComparison.Ordinal) && !full.EndsWith(".gz", StringComparison.Ordinal) ? file : null;
    }

    private bool IsImmutable(string path)
    {
        foreach (var prefix in _options.ImmutablePrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IfNoneMatch(string? header, string etag)
    {
        if (string.IsNullOrEmpty(header))
            return false;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part == "*" || part == etag || part == "W/" + etag)
                return true;
        }
        return false;
    }

    private static bool AcceptsEncoding(string? header, string encoding)
    {
        if (string.IsNullOrEmpty(header))
            return false;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries))
        {
            var semicolon = part.IndexOf(';');
            var name = semicolon >= 0 ? part[..semicolon].Trim() : part;
            if (!string.Equals(name, encoding, StringComparison.OrdinalIgnoreCase))
                continue;
            if (semicolon < 0)
                return true;
            // "br;q=0" means not acceptable.
            var parameter = part[(semicolon + 1)..].Trim();
            return !parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase) ||
                   !double.TryParse(parameter.AsSpan(2), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var q) || q > 0;
        }
        return false;
    }
}
