using System.Globalization;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

/// <summary>
/// Metadata describing a stored object for HTTP streaming responses. <see cref="ETag"/> is strong only when it comes
/// from a real version or digest (an S3 ETag); local files get a weak validator.
/// </summary>
internal readonly record struct StorageObjectMeta(
    long Length,
    DateTimeOffset LastModifiedUtc,
    string ContentType,
    string ETag);

/// <summary>Writes <paramref name="length"/> bytes starting at <paramref name="start"/> of the prepared object.</summary>
internal delegate Task StorageRangeWriter(Stream body, long start, long length, CancellationToken ct);

/// <summary>
/// Builds streaming <see cref="Response"/> instances for <c>ResponseAsync</c>, <c>DownloadAsync</c> and
/// <c>ServeAsync</c>, following Symfony's <c>BinaryFileResponse</c> and RFC 9110: one byte range on GET (a header
/// with several ranges, or any syntax error, gets the full 200), <c>If-Range</c> with a strong ETag or an exact,
/// settled Last-Modified, <c>If-None-Match</c> (weak comparison) and <c>If-Modified-Since</c>, all evaluated against
/// the validators actually sent. HEAD ignores Range. Never buffers whole files.
/// </summary>
internal static class StorageResponseBuilder
{
    private const int StreamBufferSize = 64 * 1024;

    /// <summary>Laravel's <c>ServeFile</c> Content-Security-Policy.</summary>
    internal const string SandboxPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";

    /// <summary>Laravel's <c>ServeFile</c> Cache-Control.</summary>
    internal const string NoStore = "no-store, no-cache, must-revalidate, max-age=0";

    /// <summary>
    /// A refusal (403 or 404) from the signed serve route, with the same nosniff, sandbox CSP and no-store headers as
    /// a served file, so an error body is never sniffed or rendered as active content.
    /// </summary>
    public static Response Refusal(string message, int status)
        => Response.Error(message, status)
            .WithHeader("X-Content-Type-Options", "nosniff")
            .WithHeader("Content-Security-Policy", SandboxPolicy)
            .WithHeader("Cache-Control", NoStore);

    public static Response Build(
        StorageObjectMeta meta,
        string displayName,
        string disposition,
        IReadOnlyDictionary<string, string>? headers,
        StorageRangeWriter writeRange,
        IDisposable? owner = null,
        bool sandboxed = false,
        TimeProvider? time = null)
    {
        var contentDisposition = ContentDispositionFormatter.Format(disposition, displayName);

        return Response.Custom(200, meta.ContentType, async (http, ct) =>
        {
            try
            {
                await WriteAsync(http, meta, contentDisposition, headers, writeRange, sandboxed, time ?? TimeProvider.System, ct).ConfigureAwait(false);
            }
            finally
            {
                owner?.Dispose();
            }
        });
    }

    private static async Task WriteAsync(
        HttpResponse http,
        StorageObjectMeta meta,
        string contentDisposition,
        IReadOnlyDictionary<string, string>? headers,
        StorageRangeWriter writeRange,
        bool sandboxed,
        TimeProvider time,
        CancellationToken ct)
    {
        var req = http.HttpContext.Request;
        var isHead = HttpMethods.IsHead(req.Method);

        http.Headers["Accept-Ranges"] = "bytes";
        http.Headers["ETag"] = meta.ETag;
        http.Headers["Last-Modified"] = meta.LastModifiedUtc.ToString("R", CultureInfo.InvariantCulture);
        http.Headers["Content-Disposition"] = contentDisposition;
        http.Headers["X-Content-Type-Options"] = "nosniff";

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (string.Equals(key, "Content-Type", StringComparison.OrdinalIgnoreCase))
                    http.ContentType = value;
                else
                    http.Headers[key] = value;
            }
        }

        if (sandboxed)
        {
            http.Headers["Content-Security-Policy"] = SandboxPolicy;
            http.Headers["Cache-Control"] = NoStore;
            http.Headers["X-Content-Type-Options"] = "nosniff";
            if (IsActiveContent(http.ContentType))
                http.Headers["Content-Disposition"] = ContentDispositionFormatter.ForceAttachment(http.Headers["Content-Disposition"].ToString());
        }

        // The validators actually sent, caller overrides included, are the ones compared.
        var etag = http.Headers.ETag.ToString();
        var lastModified = ParseHttpDate(http.Headers.LastModified.ToString());

        // RFC 9110 §13.1.2 / §13.1.3: If-None-Match (weak comparison) takes precedence over If-Modified-Since.
        var ifNoneMatch = req.Headers.IfNoneMatch.ToString();
        var notModified = !string.IsNullOrEmpty(ifNoneMatch)
            ? WeakMatch(ifNoneMatch, etag)
            : ParseHttpDate(req.Headers.IfModifiedSince.ToString()) is { } since && lastModified is { } lm &&
              lm.ToUnixTimeSeconds() <= since.ToUnixTimeSeconds();
        if (notModified)
        {
            // §15.4.5: a 304 carries no content; omit Content-Length rather than advertise a wrong one.
            http.StatusCode = StatusCodes.Status304NotModified;
            http.Headers.Remove("Content-Length");
            return;
        }

        // RFC 9110 §14.2: Range applies to GET only.
        var rangeHeader = req.Headers.Range.ToString();
        if (!isHead && HttpMethods.IsGet(req.Method) && !string.IsNullOrEmpty(rangeHeader) && meta.Length > 0 &&
            IfRangeAllows(req.Headers.IfRange.ToString(), etag, lastModified, time.GetUtcNow()))
        {
            var parsed = ParseSingleRange(rangeHeader, meta.Length);
            if (parsed.Kind == RangeKind.Unsatisfiable)
            {
                http.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                http.Headers["Content-Range"] = $"bytes */{meta.Length}";
                http.ContentLength = 0;
                return;
            }
            if (parsed.Kind == RangeKind.Satisfiable)
            {
                var length = parsed.End - parsed.Start + 1;
                http.StatusCode = StatusCodes.Status206PartialContent;
                http.Headers["Content-Range"] = $"bytes {parsed.Start}-{parsed.End}/{meta.Length}";
                http.ContentLength = length;
                await writeRange(http.Body, parsed.Start, length, ct).ConfigureAwait(false);
                return;
            }
        }

        http.StatusCode = StatusCodes.Status200OK;
        http.ContentLength = meta.Length;
        if (!isHead && meta.Length > 0)
            await writeRange(http.Body, 0, meta.Length, ct).ConfigureAwait(false);
    }

    /// <summary>Copies exactly <paramref name="length"/> bytes from <paramref name="source"/>; a short source is an error.</summary>
    internal static async Task CopyExactlyAsync(Stream source, Stream body, long length, CancellationToken ct)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (read == 0)
                    throw new StorageException($"The stored object ended {remaining} bytes early; it changed while it was being sent.");
                await body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// RFC 9110 §13.1.5: an entity tag must match strongly (a weak validator never does); a date must equal the
    /// Last-Modified exactly, and Last-Modified must be strong: at least one second before now (§8.8.2.2).
    /// </summary>
    internal static bool IfRangeAllows(string? ifRange, string? etag, DateTimeOffset? lastModified, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(ifRange))
            return true;
        var value = ifRange.Trim();
        if (value.StartsWith("W/", StringComparison.Ordinal))
            return false;
        if (value.StartsWith('"'))
            return !string.IsNullOrEmpty(etag) && !etag.StartsWith("W/", StringComparison.Ordinal) && string.Equals(value, etag, StringComparison.Ordinal);
        if (ParseHttpDate(value) is not { } date || lastModified is not { } modified)
            return false;
        var settled = modified.ToUnixTimeSeconds() <= now.ToUnixTimeSeconds() - 1;
        return settled && modified.ToUnixTimeSeconds() == date.ToUnixTimeSeconds();
    }

    private static bool WeakMatch(string header, string? etag)
    {
        if (string.IsNullOrEmpty(etag))
            return false;
        var opaque = etag.StartsWith("W/", StringComparison.Ordinal) ? etag[2..] : etag;
        foreach (var raw in header.Split(',', StringSplitOptions.TrimEntries))
        {
            if (raw == "*")
                return true;
            var candidate = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
            if (candidate == opaque)
                return true;
        }
        return false;
    }

    private static DateTimeOffset? ParseHttpDate(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           DateTimeOffset.TryParseExact(value.Trim(), "R", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    internal enum RangeKind { Ignore, Satisfiable, Unsatisfiable }

    internal readonly record struct ParsedRange(RangeKind Kind, long Start, long End);

    /// <summary>
    /// Parses a Range header for one range, as Symfony's <c>BinaryFileResponse</c> does. A header with several ranges,
    /// a unit other than bytes or any syntax error is ignored (the full 200 is sent). Numbers too large for Int64
    /// saturate: a huge suffix selects the whole representation, a huge start is unsatisfiable. A zero-length suffix
    /// and a start at or beyond the end are unsatisfiable (416).
    /// </summary>
    internal static ParsedRange ParseSingleRange(string header, long totalLength)
    {
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return default;
        var spec = header.AsSpan(6).Trim();
        if (spec.Length == 0 || spec.Contains(','))
            return default;
        var dash = spec.IndexOf('-');
        if (dash < 0)
            return default;
        var left = spec[..dash].Trim();
        var right = spec[(dash + 1)..].Trim();

        if (left.Length == 0)
        {
            if (!TryParseSaturating(right, out var suffix))
                return default;
            if (suffix == 0)
                return new(RangeKind.Unsatisfiable, 0, 0);
            return new(RangeKind.Satisfiable, Math.Max(0, totalLength - suffix), totalLength - 1);
        }

        if (!TryParseSaturating(left, out var start))
            return default;
        long end;
        if (right.Length == 0)
        {
            end = totalLength - 1;
        }
        else
        {
            if (!TryParseSaturating(right, out end) || end < start)
                return default;
            end = Math.Min(end, totalLength - 1);
        }
        return start >= totalLength ? new(RangeKind.Unsatisfiable, 0, 0) : new(RangeKind.Satisfiable, start, end);
    }

    private static bool TryParseSaturating(ReadOnlySpan<char> digits, out long value)
    {
        value = 0;
        if (digits.Length == 0)
            return false;
        foreach (var c in digits)
        {
            if (!char.IsAsciiDigit(c))
                return false;
            value = value > (long.MaxValue - (c - '0')) / 10 ? long.MaxValue : value * 10 + (c - '0');
        }
        return true;
    }

    /// <summary>
    /// Formats that run script or markup when a browser renders them inline. Laravel's ServeFile relies on its CSP
    /// sandbox; LaraNet also sends them as attachments on the signed route.
    /// </summary>
    internal static bool IsActiveContent(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
            return false;
        var semicolon = contentType.IndexOf(';');
        var mime = (semicolon >= 0 ? contentType[..semicolon] : contentType).Trim().ToLowerInvariant();
        return mime is "text/html" or "application/xhtml+xml" or "image/svg+xml" or "text/xml" or "application/xml"
            or "text/javascript" or "application/javascript" or "application/x-javascript" or "application/ecmascript"
            or "text/ecmascript" or "application/wasm" or "multipart/x-mixed-replace" or "application/x-shockwave-flash"
            || mime.EndsWith("+xml", StringComparison.Ordinal);
    }

    /// <summary>A weak validator for a local file: size, modification time in nanoseconds and inode.</summary>
    public static string WeakETag(long length, long mtimeSeconds, long mtimeNanoseconds, ulong inode)
        => string.Create(CultureInfo.InvariantCulture,
            $"W/\"{length:x}-{mtimeSeconds:x}.{mtimeNanoseconds:x}-{inode:x}\"");
}
