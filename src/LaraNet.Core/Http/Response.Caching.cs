using System.Buffers;
using System.Text;
using System.Text.Json;

namespace LaraNet.Core.Http;

public sealed partial class Response
{
    /// <summary>
    /// M25: the body as bytes when it is known before writing (text, bytes, source-generated JSON and resources), for
    /// <c>SetCacheHeaders</c>' ETag. False for an empty body, a reflection-based JSON body and a custom writer (a
    /// stream or a download), whose content Laravel does not hash either.
    /// </summary>
    internal bool TryGetContent(out ReadOnlyMemory<byte> content)
    {
        switch (_kind)
        {
            case BodyKind.Text:
                content = Encoding.UTF8.GetBytes(_text!);
                return true;
            case BodyKind.Utf8Bytes:
                content = _utf8Bytes;
                return true;
            case BodyKind.JsonTypeInfo:
                content = JsonSerializer.SerializeToUtf8Bytes(_jsonPayload, _jsonTypeInfo!);
                return true;
            case BodyKind.JsonResource:
                var buffer = new ArrayBufferWriter<byte>();
                ((Resources.ResourcePayload)_jsonPayload!).WriteTo(buffer);
                content = buffer.WrittenMemory;
                return true;
            default:
                content = default;
                return false;
        }
    }

    /// <summary>True for a body written by a custom writer (streams, downloads), Laravel's StreamedResponse and BinaryFileResponse.</summary>
    internal bool HasCustomBody => _kind == BodyKind.Custom;

    /// <summary>
    /// M25: Symfony's <c>setNotModified()</c>: status 304, no body, and without <c>Allow</c>, <c>Content-Encoding</c>,
    /// <c>Content-Language</c>, <c>Content-Length</c>, <c>Content-MD5</c>, <c>Content-Type</c> and <c>Last-Modified</c>.
    /// </summary>
    internal Response ToNotModified()
    {
        var copy = new Response(304, string.Empty, BodyKind.Empty);
        foreach (var (name, value) in EnumerateHeaders())
        {
            if (name.Equals("Allow", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Language", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-MD5", StringComparison.OrdinalIgnoreCase) || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Last-Modified", StringComparison.OrdinalIgnoreCase))
                continue;
            copy = ReferenceEquals(name, SetCookieKey) ? copy.WithCookie(value) : copy.WithHeader(name, value);
        }
        return copy;
    }

    /// <summary>M25: every header and cookie, in the order they were added (cookies under <c>Set-Cookie</c>).</summary>
    internal IEnumerable<(string Name, string Value)> EnumerateHeaders()
    {
        if (_headerCount >= 1 && _h0Key is not null) yield return (_h0Key, _h0Val!);
        if (_headerCount >= 2 && _h1Key is not null) yield return (_h1Key, _h1Val!);
        if (_headerCount >= 3 && _h2Key is not null) yield return (_h2Key, _h2Val!);
        if (_overflowHeaders is not null)
        {
            foreach (var kv in _overflowHeaders)
                yield return (kv.Key, kv.Value);
        }
    }
}
