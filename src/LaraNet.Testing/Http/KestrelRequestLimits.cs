using System.Text;

namespace LaraNet.Testing.Http;

/// <summary>
/// What Kestrel 10 refuses before the application sees a request, with the limits LaraNet's hosts keep at Kestrel's
/// defaults (measured on raw Kestrel and on the ASP.NET Core host; review N1):
/// <list type="bullet">
/// <item>A request line (<c>GET /target HTTP/1.1</c> and its CRLF) over 8192 bytes: 414 URI Too Long
/// (<c>MaxRequestLineSize</c>).</item>
/// <item>Header lines over 32768 bytes in all, each counted as name, <c>": "</c>, the value's UTF-8 bytes and CRLF:
/// 431 Request Header Fields Too Large (<c>MaxRequestHeadersTotalSize</c>).</item>
/// <item>More than 100 headers: 431 (<c>MaxRequestHeaderCount</c>).</item>
/// <item>A target with <c>#</c>, a space, NUL, CR, LF or a non-ASCII character, or one that does not start with
/// <c>/</c> (other than an absolute URL or <c>*</c>): 400 Bad Request. Kestrel accepts other characters, such as
/// <c>"</c>, <c>&lt;</c>, <c>|</c>, tab and other control characters.</item>
/// </list>
/// A client never sends such a request to the application, so the in-process client throws instead of running it.
/// </summary>
internal static class KestrelRequestLimits
{
    internal const int MaxRequestLineSize = 8192;
    internal const int MaxRequestHeadersTotalSize = 32 * 1024;
    internal const int MaxRequestHeaderCount = 100;

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when Kestrel would answer the request with 400, 414 or 431.
    /// <paramref name="headers"/> are the header lines as sent, the transport's <c>Content-Length</c> included.
    /// </summary>
    internal static void Check(string method, string target, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        var invalid = InvalidTargetCharacter(target);
        if (invalid >= 0)
            throw new ArgumentException(
                $"Kestrel answers 400 Bad Request to the request target [{target}]: it cannot hold {Describe(target[invalid])}. " +
                "A browser or HttpClient removes a #fragment and percent-encodes spaces and non-ASCII text; TestApplication does too.", "target");
        if (!target.StartsWith('/') && target != "*" && !target.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException($"Kestrel answers 400 Bad Request to the request target [{target}]: it must start with '/'.", "target");

        var line = Encoding.UTF8.GetByteCount(method) + 1 + Encoding.UTF8.GetByteCount(target) + " HTTP/1.1\r\n".Length;
        if (line > MaxRequestLineSize)
            throw new ArgumentException(
                $"Kestrel answers 414 URI Too Long to this request: its request line is {line} bytes, over Kestrel's MaxRequestLineSize " +
                $"of {MaxRequestLineSize} (method, target, \" HTTP/1.1\" and CRLF). Target: {Shorten(target)}", "target");

        if (headers.Count > MaxRequestHeaderCount)
            throw new ArgumentException(
                $"Kestrel answers 431 Request Header Fields Too Large to this request: it has {headers.Count} headers, over Kestrel's " +
                $"MaxRequestHeaderCount of {MaxRequestHeaderCount}.", nameof(headers));
        var total = 0;
        foreach (var (name, value) in headers)
            total += Encoding.UTF8.GetByteCount(name) + 2 + Encoding.UTF8.GetByteCount(value) + 2;
        if (total > MaxRequestHeadersTotalSize)
        {
            var largest = headers.MaxBy(static h => h.Key.Length + h.Value.Length);
            throw new ArgumentException(
                $"Kestrel answers 431 Request Header Fields Too Large to this request: its header lines are {total} bytes, over Kestrel's " +
                $"MaxRequestHeadersTotalSize of {MaxRequestHeadersTotalSize} (each header counts as name, \": \", value and CRLF). " +
                $"The largest is [{largest.Key}], {Encoding.UTF8.GetByteCount(largest.Value)} bytes.", nameof(headers));
        }
    }

    private static int InvalidTargetCharacter(string target)
    {
        for (var i = 0; i < target.Length; i++)
        {
            if (target[i] is '#' or ' ' or '\0' or '\r' or '\n' or > (char)0x7F)
                return i;
        }
        return -1;
    }

    private static string Describe(char c) => c switch
    {
        '#' => "'#' (a fragment is never sent)",
        ' ' => "a raw space",
        _ => $"the character U+{(int)c:X4}",
    };

    private static string Shorten(string target) => target.Length <= 120 ? target : target[..120] + "…";
}
