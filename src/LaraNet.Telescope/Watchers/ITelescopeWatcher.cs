using LaraNet.Core.Events;

namespace LaraNet.Telescope.Watchers;

/// <summary>A Telescope watcher that attaches to LaraNet events/hooks when Telescope is enabled.</summary>
public interface ITelescopeWatcher : IDisposable
{
    void Register(Telescope telescope, EventDispatcher events);
}

internal static class GlobMatcher
{
    /// <summary>Simple wildcard matcher supporting <c>*</c> and <c>?</c> without regex backtracking (ReDoS-safe).</summary>
    public static bool IsMatch(string pattern, string input, bool ignoreCase = true)
    {
        if (string.IsNullOrEmpty(pattern))
            return false;
        var p = pattern.TrimStart('/');
        var s = input.TrimStart('/');
        if (ignoreCase)
        {
            p = p.ToLowerInvariant();
            s = s.ToLowerInvariant();
        }

        int pi = 0, si = 0, starIdx = -1, matchIdx = 0;
        while (si < s.Length)
        {
            if (pi < p.Length && (p[pi] == '?' || p[pi] == s[si]))
            {
                pi++;
                si++;
            }
            else if (pi < p.Length && p[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = si;
            }
            else if (starIdx >= 0)
            {
                pi = starIdx + 1;
                si = ++matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (pi < p.Length && p[pi] == '*')
            pi++;
        return pi == p.Length;
    }

    public static bool MatchesAny(IEnumerable<string> patterns, string input)
    {
        foreach (var pattern in patterns)
        {
            if (IsMatch(pattern, input))
                return true;
        }
        return false;
    }
}
