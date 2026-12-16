using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// The <c>regex</c> and <c>not_regex</c> patterns, converted by <see cref="PcreSyntax"/> and cached by pattern (the
/// patterns are the developer's rule parameters, not request input).
/// </summary>
/// <remarks>
/// A pattern that <see cref="RegexOptions.NonBacktracking"/> can run (no backreferences, lookarounds, atomic groups
/// or possessive quantifiers, <c>\G</c>) runs in time linear in the subject. Any other pattern runs on the
/// backtracking engine with a <see cref="MatchTimeout"/>, charged to the run's <see cref="RegexBudget"/>. A match that
/// times out, or that would start after the budget is spent, answers as PHP's <c>preg_match</c> does when PCRE reaches
/// <c>pcre.backtrack_limit</c>: it returns <c>false</c>, and both <c>regex</c> (<c>preg_match(...) &gt; 0</c>) and
/// <c>not_regex</c> (<c>preg_match(...) === 0</c>) fail.
/// </remarks>
internal static class PcreRegex
{
    /// <summary>
    /// How long one backtracking match may run: 25 ms. PCRE stops at 1,000,000 backtracks (about 2 ms on a
    /// catastrophic pattern); .NET counts time, not steps, so the limit is about ten times more generous, which keeps a
    /// legitimate match on a slow or busy machine from failing, and a pattern near the limit can differ.
    /// </summary>
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(25);

    private static readonly ConcurrentDictionary<string, Compiled> Cache = new(StringComparer.Ordinal);

    internal sealed record Compiled(Regex Regex, bool Bytes)
    {
        /// <summary>
        /// The <c>preg_match</c> result: 1, 0, or null (PHP's <c>false</c>) when a backtracking match hit the limit or
        /// <paramref name="budget"/> is already spent.
        /// </summary>
        public int? Match(string subject, RegexBudget budget)
        {
            var input = Bytes ? PcreSyntax.ToBytes(subject) : subject;
            if (IsLinear)
                return Regex.IsMatch(input) ? 1 : 0;
            if (budget.Refuse())
                return null;
            var start = Stopwatch.GetTimestamp();
            try
            {
                return Regex.IsMatch(input) ? 1 : 0;
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
            finally
            {
                budget.Charge(start);
            }
        }

        /// <summary>True when the pattern runs on the linear-time engine.</summary>
        public bool IsLinear => (Regex.Options & RegexOptions.NonBacktracking) != 0;
    }

    /// <summary>
    /// The compiled pattern. An invalid or unsupported pattern throws: in a Laravel application <c>preg_match</c>'s
    /// warning becomes an <c>ErrorException</c>, and LaraNet reports the pattern at build time (LN202) when the rule is
    /// a literal.
    /// </summary>
    internal static Compiled Get(string pattern) => Cache.GetOrAdd(pattern, static p =>
    {
        if (!PcreSyntax.TryConvert(p, out var converted, out var options, out var bytes, out var error))
            throw new InvalidOperationException($"preg_match(): {error} in pattern {p}");
        try
        {
            return new Compiled(new Regex(converted, options | RegexOptions.NonBacktracking), bytes);
        }
        catch (NotSupportedException)
        {
            return new Compiled(new Regex(converted, options, MatchTimeout), bytes);
        }
    });
}
