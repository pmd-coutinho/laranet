using System.Globalization;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// Laravel's <c>ValidatePostSize</c>: a request whose <c>Content-Length</c> is over the limit is refused with a 413
/// (<see cref="Exceptions.PostTooLargeException"/>, "The POST data is too large.") before anything reads its body.
/// </summary>
/// <remarks>
/// <para>PHP has one limit, <c>post_max_size</c>. A .NET server has its own (Kestrel's <c>MaxRequestBodySize</c>, 30,000,000
/// bytes unless the application changed it), so the default instance uses that one: it compares <c>Content-Length</c>
/// with the server's limit for this request, answers Laravel's 413 before the body is read, and never changes the limit.
/// A limit the application raised (or removed, with null) stays as it is.</para>
/// <para>An explicit limit (<c>m.ValidatePostSize(bytes)</c>, or <see cref="ValidatePostSize(long)"/>) is enforced on top:
/// a larger <c>Content-Length</c> is refused, and the server's limit for the request is lowered to it when it is
/// larger, so a chunked body without a length is cut off at the limit while it is read. 0 turns the check off, as
/// <c>post_max_size = 0</c> does.</para>
/// </remarks>
public sealed class ValidatePostSize : IMiddleware
{
    private readonly long? _max;

    /// <summary>Checks <c>Content-Length</c> against the server's own body limit, and never changes that limit.</summary>
    public ValidatePostSize()
    {
    }

    /// <summary>An explicit limit in bytes, which also lowers the server's limit for the request; 0 for none.</summary>
    public ValidatePostSize(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        _max = maxBytes;
    }

    /// <summary>The explicit limit in bytes (0: none), or null when the server's own limit applies.</summary>
    public long? MaxBytes => _max;

    /// <summary>
    /// <c>getPostMaxSize()</c>: PHP's shorthand (<c>8M</c>, <c>512K</c>, <c>1G</c>, or bytes), read as PHP's <c>(int)</c>
    /// cast reads the leading digits.
    /// </summary>
    public static long ParsePhpSize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        value = value.Trim();
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plain))
            return plain;
        var digits = 0;
        while (digits < value.Length && (char.IsAsciiDigit(value[digits]) || (digits == 0 && value[0] is '-' or '+')))
            digits++;
        var number = digits == 0 || (digits == 1 && value[0] is '-' or '+') ? 0 : long.Parse(value.AsSpan(0, digits), NumberStyles.Integer, CultureInfo.InvariantCulture);
        return value.Length == 0 ? 0 : char.ToUpperInvariant(value[^1]) switch
        {
            'K' => number * 1024,
            'M' => number * 1048576,
            'G' => number * 1073741824,
            _ => number,
        };
    }

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var size = request.Raw?.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        long? limit;
        if (_max is { } max)
        {
            if (max <= 0)
                return next(request);
            limit = max;
        }
        else
        {
            // The server's limit: null (no limit, or no server behind this request) checks nothing.
            limit = size?.MaxRequestBodySize;
            if (limit is null)
                return next(request);
        }
        var length = request.Raw?.ContentLength ?? (request.Header("Content-Length") is { } header && long.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null);
        if (length > limit)
            throw new Exceptions.PostTooLargeException("The POST data is too large.");
        if (_max is not null && size is { IsReadOnly: false } && (size.MaxRequestBodySize is null || size.MaxRequestBodySize > _max))
            size.MaxRequestBodySize = _max;
        return next(request);
    }
}
