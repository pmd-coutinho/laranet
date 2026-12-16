using System.Globalization;
using LaraNet.Core.Http;
using LaraNet.Core.IO;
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

    /// <summary>
    /// Absolute paths of symbolic links below <see cref="Root"/> that may be followed (for example
    /// <c>public/storage</c>). No other link is followed; <c>AddStorage</c> adds its configured links. A mount listed
    /// here has no configured target: it is bound to the directory the link reaches when the handler first uses it.
    /// </summary>
    public IList<string> Mounts { get; } = new List<string>();
}

/// <summary>
/// A symbolic link below the static root that the handler may follow: the one intended mount, such as
/// <c>public/storage</c> created by <c>storage:link</c>. Everything beneath a mount, and every other path, is opened
/// without following links. <c>AddStorage</c> registers one for each configured link, with its configured
/// <paramref name="Target"/>.
/// </summary>
/// <remarks>
/// The handler opens the mount's directory once (the <paramref name="Target"/>, or without one the directory the link
/// reaches at first use) and serves every request beneath that held directory. Each request also checks that the
/// link still reaches the same directory (device and inode); a link that was removed or now points anywhere else is
/// answered with 404 and never followed. Re-pointing a link, or deleting and re-creating the target directory, takes
/// effect at the next start of the application.
/// </remarks>
public sealed record StaticFileMount(string LinkPath, string? Target = null);

/// <summary>
/// Serves files from <see cref="StaticFileOptions.Root"/> for GET and HEAD requests that match no route. Sends a
/// strong ETag and Last-Modified, answers <c>If-None-Match</c> with 304, and serves a precompressed <c>.br</c> or
/// <c>.gz</c> sibling when the client accepts it (with <c>Vary: Accept-Encoding</c>). Never serves a path segment
/// starting with a dot, a file type it cannot name, or anything reached through a symbolic link: the root is opened
/// once and every request walks from that handle without following links, except the configured
/// <see cref="StaticFileMount"/> links themselves. Metadata and bytes come from the same open file. Content types come
/// from ASP.NET Core's <see cref="FileExtensionContentTypeProvider"/>.
/// </summary>
public sealed class StaticFileHandler : IUnmatchedRequestHandler, IDisposable
{
    private const string ImmutableCache = "public, max-age=31536000, immutable";
    private const string RevalidateCache = "public, max-age=0, must-revalidate";
    private readonly string _root;
    private readonly StaticFileOptions _options;
    private readonly FileExtensionContentTypeProvider _types = new();
    private readonly MountState[] _mounts;
    private readonly object _gate = new();
    private SecureRoot? _rootHandle;

    public StaticFileHandler(StaticFileOptions options)
        : this(options, [])
    {
    }

    public StaticFileHandler(StaticFileOptions options, IEnumerable<StaticFileMount> mounts)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(mounts);
        _options = options;
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Root));
        var relative = new List<MountState>();
        foreach (var mount in mounts.Concat(options.Mounts.Select(m => new StaticFileMount(m))))
        {
            var rel = Path.GetRelativePath(_root, Path.GetFullPath(mount.LinkPath));
            if (rel == "." || Path.IsPathRooted(rel) || rel.StartsWith("..", StringComparison.Ordinal))
                continue;
            var target = mount.Target is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(mount.Target));
            relative.Add(new MountState(rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries), target));
        }
        _mounts = [.. relative.OrderByDescending(m => m.Segments.Length)];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _rootHandle?.Dispose();
            _rootHandle = null;
            foreach (var mount in _mounts)
            {
                mount.Bound?.Dispose();
                mount.Bound = null;
            }
        }
    }

    /// <summary>One configured mount: its link below the root, its configured target, and the directory it is bound to.</summary>
    private sealed class MountState(string[] segments, string? target)
    {
        public string[] Segments { get; } = segments;
        public string Link { get; } = string.Join('/', segments);
        public string? Target { get; } = target;
        public SecureRoot? Bound { get; set; }
        public (ulong Device, ulong Inode)? Identity { get; set; }
        public string? BoundPath { get; set; }
    }

    /// <summary>
    /// The directory a mount is bound to, opened once: its configured target, or without one the directory the link
    /// reaches now. Null (answered with 404, retried on the next request) while it cannot be opened.
    /// </summary>
    private SecureRoot? Bind(SecureRoot root, MountState mount)
    {
        lock (_gate)
        {
            if (mount.Bound is not null)
                return mount.Bound;
            SecureRoot? bound = null;
            try
            {
                bound = mount.Target is not null ? SecureRoot.Open(mount.Target) : root.OpenMount(mount.Link);
                if (bound is null)
                    return null;
                mount.Identity = bound.Identity();
                mount.BoundPath = mount.Identity is null ? FinalTarget(bound.FullPath) : null;
                mount.Bound = bound;
                bound = null;
                return mount.Bound;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                bound?.Dispose();
            }
        }
    }

    /// <summary>
    /// True when the link still reaches the directory the mount is bound to. The link is opened (the only link ever
    /// followed) and its device and inode compared with the held directory's; on the path-based fallback, which has
    /// no descriptors, the link's final target path is compared instead.
    /// </summary>
    private static bool LinkStillReaches(SecureRoot root, MountState mount)
    {
        try
        {
            using var current = root.OpenMount(mount.Link);
            if (current is null)
                return false;
            if (mount.Identity is { } identity)
                return current.Identity() == identity;
            return string.Equals(FinalTarget(current.FullPath), mount.BoundPath, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string FinalTarget(string path)
    {
        var resolved = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
    }

    private SecureRoot? RootHandle()
    {
        lock (_gate)
        {
            if (_rootHandle is not null)
                return _rootHandle;
            try
            {
                return _rootHandle = SecureRoot.Open(_root);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    public ValueTask<Response?> TryHandleAsync(Request request)
    {
        if (request.Method is not ("GET" or "HEAD") || Segments(request.Path) is not { } segments ||
            !_types.TryGetContentType(segments[^1], out var contentType) || RootHandle() is not { } root)
            return ValueTask.FromResult<Response?>(null);

        // A request under a mount is resolved from the directory the mount was bound to when first used; the link
        // must still reach that same directory, and is never followed anywhere else.
        var anchor = root;
        var rest = segments;
        foreach (var candidate in _mounts)
        {
            if (segments.Length > candidate.Segments.Length && segments.AsSpan(0, candidate.Segments.Length).SequenceEqual(candidate.Segments))
            {
                if (Bind(root, candidate) is not { } bound || !LinkStillReaches(root, candidate))
                    return ValueTask.FromResult<Response?>(null);
                anchor = bound;
                rest = segments[candidate.Segments.Length..];
                break;
            }
        }

        {
            var relative = string.Join('/', rest);
            var file = Open(anchor, relative);
            if (file is null)
                return ValueTask.FromResult<Response?>(null);

            // Prefer Brotli, then gzip, when the client accepts it and a precompressed sibling (not a link) exists.
            var accept = request.Header("Accept-Encoding");
            var (served, encoding) = (file, (string?)null);
            var hasVariant = false;
            foreach (var (extension, name) in Encodings)
            {
                var variant = Open(anchor, relative + extension);
                if (variant is null)
                    continue;
                hasVariant = true;
                if (encoding is null && AcceptsEncoding(accept, name))
                    (served, encoding) = (variant, name);
                else
                    variant.Dispose();
            }
            if (!ReferenceEquals(served, file))
                file.Dispose();

            var info = served.Info;
            var modified = info.LastModified;
            var etag = $"\"{info.Length.ToString("x", CultureInfo.InvariantCulture)}-{modified.UtcTicks.ToString("x", CultureInfo.InvariantCulture)}\"";
            var cache = IsImmutable(request.Path) ? ImmutableCache : RevalidateCache;
            var lastModified = modified.ToString("R", CultureInfo.InvariantCulture);

            Response response;
            if (IfNoneMatch(request.Header("If-None-Match"), etag))
            {
                served.Dispose();
                response = Response.Empty(304);
            }
            else
            {
                var length = info.Length;
                var head = request.Method == "HEAD";
                response = Response.Custom(200, contentType, async (http, ct) =>
                {
                    try
                    {
                        http.ContentLength = length;
                        if (!head)
                            await CopyAsync(served, http.Body, length, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        served.Dispose();
                    }
                });
                if (encoding is not null)
                    response = response.WithHeader("Content-Encoding", encoding);
            }

            response = response.WithHeader("ETag", etag).WithHeader("Cache-Control", cache).WithHeader("Last-Modified", lastModified);
            if (hasVariant)
                response = response.WithHeader("Vary", "Accept-Encoding");
            return ValueTask.FromResult<Response?>(response);
        }
    }

    private static readonly (string Extension, string Name)[] Encodings = [(".br", "br"), (".gz", "gzip")];

    private static SecureFile? Open(SecureRoot anchor, string relative)
    {
        try
        {
            return anchor.OpenFile(relative);
        }
        catch (IOException)
        {
            // Missing, not a regular file, or reached through a link: not served.
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task CopyAsync(SecureFile file, Stream body, long length, CancellationToken ct)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long offset = 0;
            while (offset < length)
            {
                var n = await RandomAccess.ReadAsync(file.Handle, buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - offset)), offset, ct).ConfigureAwait(false);
                if (n == 0)
                    throw new IOException("The file was truncated while it was being sent.");
                await body.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                offset += n;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The request path's segments, or null for a path the handler never serves.</summary>
    private static string[]? Segments(string path)
    {
        if (path.Length < 2 || path[0] != '/' || path.Contains('\\') || path.Contains('\0') || path.Contains("//", StringComparison.Ordinal))
            return null;
        var segments = path[1..].Split('/');
        foreach (var segment in segments)
        {
            // No "..", no hidden files (.env, .git, .vite/manifest.json), no empty segment (trailing slash).
            if (segment.Length == 0 || segment[0] == '.')
                return null;
        }
        // A precompressed file is served only as the variant of its original.
        var last = segments[^1];
        return last.EndsWith(".br", StringComparison.Ordinal) || last.EndsWith(".gz", StringComparison.Ordinal) ? null : segments;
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
