using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.RegularExpressions;
using LaraNet.Core.Events;

namespace LaraNet.Pulse.Recorders;

/// <summary>Contract for Pulse recorders, supporting deterministic <see cref="IDisposable"/> listener cleanup.</summary>
public interface IPulseRecorder : IDisposable
{
    void Register(Pulse pulse, EventDispatcher events);
}

internal static class RecorderHelpers
{
    private static readonly ConcurrentDictionary<string, Regex> s_regexCache = new(StringComparer.Ordinal);

    public static bool ShouldSample(double sampleRate)
    {
        if (sampleRate >= 1.0)
            return true;
        if (sampleRate <= 0.0)
            return false;
        return Random.Shared.NextDouble() < sampleRate;
    }

    public static bool ShouldIgnore(string value, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0 || string.IsNullOrEmpty(value))
            return false;

        foreach (var pattern in patterns)
        {
            if (string.IsNullOrEmpty(pattern))
                continue;
            var rx = GetRegex(pattern);
            if (rx.IsMatch(value))
                return true;
        }
        return false;
    }

    public static string ApplyGroups(string value, IReadOnlyDictionary<string, string> groups)
    {
        if (groups.Count == 0 || string.IsNullOrEmpty(value))
            return value;

        var current = value;
        foreach (var (pattern, replacement) in groups)
        {
            if (string.IsNullOrEmpty(pattern))
                continue;
            var rx = GetRegex(pattern);
            if (rx.IsMatch(current))
                current = rx.Replace(current, replacement);
        }
        return current;
    }

    public static int ResolveThreshold(string key, int defaultMs, IReadOnlyDictionary<string, int> perPattern)
    {
        if (perPattern.Count > 0 && !string.IsNullOrEmpty(key))
        {
            foreach (var (pattern, ms) in perPattern)
            {
                if (!string.IsNullOrEmpty(pattern) && GetRegex(pattern).IsMatch(key))
                    return ms;
            }
        }
        return defaultMs;
    }

    public static string? DefaultExtractUserId(object? user)
    {
        if (user is null)
            return null;
        if (user is string s)
            return s;
        if (user is ClaimsPrincipal principal)
        {
            return principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? principal.FindFirst("sub")?.Value
                ?? principal.Identity?.Name;
        }
        if (user is LaraNet.Core.Auth.IAuthenticatable auth)
            return auth.GetAuthIdentifier()?.ToString();
        if (user is IReadOnlyDictionary<string, object?> dict)
        {
            if (dict.TryGetValue("Id", out var id) || dict.TryGetValue("id", out id) || dict.TryGetValue("UserId", out id))
                return id?.ToString();
        }
        return user.ToString();
    }

    public static string FormatExceptionLocation(Exception ex)
    {
        if (string.IsNullOrWhiteSpace(ex.StackTrace))
            return string.Empty;
        using var reader = new StringReader(ex.StackTrace);
        var first = reader.ReadLine()?.Trim();
        return first is null ? string.Empty : PulseScrubber.TruncateUtf8(first, 256);
    }

    private static Regex GetRegex(string pattern)
    {
        return s_regexCache.GetOrAdd(pattern, static p =>
        {
            // Support Laravel-style `#pattern#i` or `/pattern/` delimiters as well as plain .NET regexes.
            var normalized = p;
            var options = RegexOptions.Compiled;
            if (p.Length >= 2 && (p[0] is '#' or '/'))
            {
                var delim = p[0];
                var last = p.LastIndexOf(delim);
                if (last > 0)
                {
                    normalized = p[1..last];
                    var flags = p[(last + 1)..];
                    if (flags.Contains('i'))
                        options |= RegexOptions.IgnoreCase;
                }
            }
            return new Regex(normalized, options, TimeSpan.FromMilliseconds(100));
        });
    }
}
