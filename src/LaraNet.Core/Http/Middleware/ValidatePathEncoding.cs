using System.Text.Unicode;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// M25: Laravel 12's <c>ValidatePathEncoding</c>, first in its global stack: a path whose percent-decoded bytes are not
/// valid UTF-8 is a 400 "Malformed URL." (Kestrel leaves such sequences encoded in the path it decodes). Allocates
/// nothing for a path without a percent sign.
/// </summary>
public sealed class ValidatePathEncoding : IMiddleware
{
    public static readonly ValidatePathEncoding Instance = new();

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var raw = request.Raw?.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        var path = raw is { Length: > 0 } target ? PathOf(target) : request.Path.AsSpan();
        if (path.IndexOf('%') >= 0 && !IsValid(path))
            throw new Exceptions.MalformedUrlException();
        return next(request);
    }

    private static ReadOnlySpan<char> PathOf(string target)
    {
        var query = target.IndexOf('?');
        return query < 0 ? target : target.AsSpan(0, query);
    }

    /// <summary><c>mb_check_encoding(rawurldecode($path), 'UTF-8')</c>.</summary>
    internal static bool IsValid(ReadOnlySpan<char> path)
    {
        Span<byte> stack = stackalloc byte[256];
        var bytes = path.Length <= stack.Length ? stack : new byte[path.Length];
        var length = 0;
        for (var i = 0; i < path.Length; i++)
        {
            var c = path[i];
            if (c == '%' && i + 2 < path.Length && IsHex(path[i + 1]) && IsHex(path[i + 2]))
            {
                bytes[length++] = (byte)((Hex(path[i + 1]) << 4) | Hex(path[i + 2]));
                i += 2;
            }
            else if (c < 0x80)
            {
                bytes[length++] = (byte)c;
            }
            else
            {
                // Already decoded text (a non-ASCII char in the path) is valid UTF-16, so valid once encoded.
                if (char.IsSurrogate(c))
                {
                    if (!(char.IsHighSurrogate(c) && i + 1 < path.Length && char.IsLowSurrogate(path[i + 1])))
                        return false;
                    i++; // the low surrogate of a valid pair is part of the same character
                }
                bytes[length++] = (byte)'a';
            }
        }
        return Utf8.IsValid(bytes[..length]);
    }

    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);

    private static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
}
