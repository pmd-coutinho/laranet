using System.Text.RegularExpressions;

namespace LaraNet.Core.Routing;

/// <summary>
/// Per-parameter route value constraint attached via <c>Where</c>, <c>WhereNumber</c>, <c>WhereAlpha</c>,
/// <c>WhereAlphaNumeric</c>, <c>WhereUuid</c>, <c>WhereUlid</c>, <c>WhereIn</c>, or global <c>Pattern</c>.
/// Built-in constraints evaluate directly on <see cref="ReadOnlySpan{T}"/> with zero heap allocations.
/// </summary>
public sealed class RouteParameterConstraint
{
    private enum Kind : byte
    {
        Number,
        Alpha,
        AlphaNumeric,
        Uuid,
        Ulid,
        In,
        Regex
    }

    // A backstop only: the linear-time engine cannot backtrack, and a tight wall-clock timeout would turn a GC pause
    // or a descheduled thread into a false miss.
    private static readonly TimeSpan LinearTimeout = TimeSpan.FromSeconds(1);
    private static TimeSpan s_backtrackingTimeout = TimeSpan.FromMilliseconds(1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Pattern, TimeSpan Timeout), RouteParameterConstraint> s_backtrackingCache = new();

    // The last two values that timed out on this thread during the current request, so the several trees and the
    // catch-all retry of one request pay for a catastrophic pattern about once per distinct value instead of once per
    // evaluation. The kernel clears them when it starts matching a request: a timeout is wall-clock time, so a pause
    // must not turn into a miss that later requests inherit.
    [ThreadStatic] private static RouteParameterConstraint? t_timedOut0, t_timedOut1;
    [ThreadStatic] private static string? t_timedOutValue0, t_timedOutValue1;

    private readonly Kind _kind;
    private readonly string[]? _allowedValues;
    private readonly Regex? _regex;
    private readonly bool _backtracking;

    internal bool IsRegex => _kind == Kind.Regex;

    /// <summary>True when the pattern needs the backtracking engine (lookarounds, backreferences) and is bounded only by its timeout.</summary>
    internal bool UsesBacktracking => _backtracking;

    private RouteParameterConstraint(Kind kind, string[]? allowedValues = null, Regex? regex = null, bool backtracking = false)
    {
        _kind = kind;
        _allowedValues = allowedValues;
        _regex = regex;
        _backtracking = backtracking;
    }

    /// <summary>
    /// The per-evaluation timeout for <c>where</c> patterns that the linear-time engine cannot run (lookarounds,
    /// backreferences). Default 1 ms. A timeout counts as a miss, as PCRE's <c>pcre.backtrack_limit</c> does in PHP.
    /// Set it before routes are mapped: each constraint reads it when it is created.
    /// </summary>
    public static TimeSpan BacktrackingTimeout
    {
        get => s_backtrackingTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromSeconds(1));
            s_backtrackingTimeout = value;
        }
    }

    public static RouteParameterConstraint Number { get; } = new(Kind.Number);
    public static RouteParameterConstraint Alpha { get; } = new(Kind.Alpha);
    public static RouteParameterConstraint AlphaNumeric { get; } = new(Kind.AlphaNumeric);
    public static RouteParameterConstraint Uuid { get; } = new(Kind.Uuid);
    public static RouteParameterConstraint Ulid { get; } = new(Kind.Ulid);

    public static RouteParameterConstraint In(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var arr = values as string[] ?? values.ToArray();
        return new RouteParameterConstraint(Kind.In, allowedValues: arr);
    }

    public static RouteParameterConstraint FromRegex(string pattern)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        // Fast-path common Laravel patterns to zero-alloc span checks
        if (pattern == "[0-9]+") return Number;
        if (pattern == "[a-zA-Z]+") return Alpha;
        if (pattern == "[a-zA-Z0-9]+") return AlphaNumeric;

        return FromRegex(pattern, s_backtrackingTimeout);
    }

    internal static RouteParameterConstraint FromRegex(string pattern, TimeSpan backtrackingTimeout)
    {
        // Anchor the pattern to match the entire segment, as Symfony/Laravel route requirements do.
        var anchored = $@"\A(?:{pattern})\z";
        try
        {
            // Linear time in the input: no catastrophic backtracking is possible.
            var linear = new Regex(anchored, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, LinearTimeout);
            return new RouteParameterConstraint(Kind.Regex, regex: linear);
        }
        catch (NotSupportedException)
        {
            // Lookarounds and backreferences need the backtracking engine; a short timeout bounds it. One instance per
            // pattern, so the timed-out memo below holds across the routes that share a pattern.
            return s_backtrackingCache.GetOrAdd((anchored, backtrackingTimeout), static key =>
                new RouteParameterConstraint(Kind.Regex, regex: new Regex(key.Pattern, RegexOptions.CultureInvariant, key.Timeout), backtracking: true));
        }
    }

    public bool IsMatch(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;

        return _kind switch
        {
            Kind.Number => IsAllDigits(value),
            Kind.Alpha => IsAllAlpha(value),
            Kind.AlphaNumeric => IsAllAlphaNumeric(value),
            Kind.Uuid => IsUuid(value),
            Kind.Ulid => IsUlid(value),
            Kind.In => IsInAllowed(value),
            Kind.Regex => MatchRegex(value),
            _ => false
        };
    }

    private static bool IsAllDigits(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
                return false;
        }
        return true;
    }

    private static bool IsAllAlpha(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiLetter(span[i]))
                return false;
        }
        return true;
    }

    private static bool IsAllAlphaNumeric(ReadOnlySpan<char> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(span[i]))
                return false;
        }
        return true;
    }

    private static bool IsUuid(ReadOnlySpan<char> span)
    {
        // Canonical 36-char UUID: 8-4-4-4-12 hex digits (case-insensitive, matching Laravel's whereUuid)
        if (span.Length != 36)
            return false;
        if (span[8] != '-' || span[13] != '-' || span[18] != '-' || span[23] != '-')
            return false;

        for (var i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23)
                continue;
            if (!char.IsAsciiHexDigit(span[i]))
                return false;
        }
        return true;
    }

    private static bool IsUlid(ReadOnlySpan<char> span)
    {
        // ULID: 26 chars Crockford Base32 (case-insensitive in Laravel's whereUlid: [0-7][0-9A-HJKMNP-TV-Za-hjkmnp-tv-z]{25})
        if (span.Length != 26)
            return false;
        if (span[0] is < '0' or > '7')
            return false;

        for (var i = 1; i < 26; i++)
        {
            var c = char.ToUpperInvariant(span[i]);
            var valid = (c is >= '0' and <= '9') ||
                        (c is >= 'A' and <= 'H') ||
                        (c is 'J' or 'K' or 'M' or 'N') ||
                        (c is >= 'P' and <= 'T') ||
                        (c is >= 'V' and <= 'Z');
            if (!valid)
                return false;
        }
        return true;
    }

    private bool IsInAllowed(ReadOnlySpan<char> span)
    {
        var allowed = _allowedValues;
        if (allowed is null)
            return false;
        for (var i = 0; i < allowed.Length; i++)
        {
            if (span.Equals(allowed[i].AsSpan(), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool MatchRegex(ReadOnlySpan<char> span)
    {
        if (_backtracking && TimedOutBefore(span))
            return false;
        try
        {
            return _regex!.IsMatch(span);
        }
        catch (RegexMatchTimeoutException)
        {
            RememberTimeout(span);
            return false;
        }
    }

    /// <summary>Forgets the timeouts remembered on this thread. Called by the kernel before it matches a request.</summary>
    internal static void BeginRequest()
    {
        if (t_timedOut0 is null)
            return;
        t_timedOut0 = t_timedOut1 = null;
        t_timedOutValue0 = t_timedOutValue1 = null;
    }

    private bool TimedOutBefore(ReadOnlySpan<char> span)
        => (ReferenceEquals(t_timedOut0, this) && span.SequenceEqual(t_timedOutValue0))
           || (ReferenceEquals(t_timedOut1, this) && span.SequenceEqual(t_timedOutValue1));

    private void RememberTimeout(ReadOnlySpan<char> span)
    {
        t_timedOut1 = t_timedOut0;
        t_timedOutValue1 = t_timedOutValue0;
        t_timedOut0 = this;
        t_timedOutValue0 = span.ToString();
    }
}
