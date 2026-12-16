using System.Diagnostics;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// The time one validation run (<see cref="Validator.Passes"/>) may spend in backtracking regex matches, shared by
/// every <c>regex</c>, <c>not_regex</c> and <c>url</c> evaluation of the run. Once it is spent, a backtracking match
/// answers PHP's <c>false</c> at once, without running. Matches on the linear-time NonBacktracking engine are not
/// charged: they cannot be catastrophic.
/// </summary>
/// <remarks>
/// PCRE bounds each <c>preg_match</c> by steps (<c>pcre.backtrack_limit</c>, 1,000,000), about 2 ms on a
/// catastrophic pattern, and has no limit per request. .NET bounds a match by time only, and a timed-out match costs
/// its whole limit, so a list of catastrophic items would add up (100 items × the limit). The budget caps the regex
/// time of one run at <see cref="PerRun"/> plus at most one <see cref="PcreRegex.MatchTimeout"/>.
/// </remarks>
internal sealed class RegexBudget
{
    /// <summary>The regex time one validation run may spend: 250 ms.</summary>
    internal static readonly TimeSpan PerRun = TimeSpan.FromMilliseconds(250);

    private long _remaining = (long)(PerRun.TotalSeconds * Stopwatch.Frequency);
    private int _ran;
    private int _refused;

    /// <summary>
    /// Tests only: when set, every budget a validation run in this async flow creates is added here, so a test can
    /// check what the budget did (<see cref="Ran"/>, <see cref="Refused"/>) instead of how long the run took.
    /// </summary>
    internal static readonly AsyncLocal<System.Collections.Concurrent.ConcurrentQueue<RegexBudget>?> Observed = new();

    /// <summary>Starts the budget of one validation run.</summary>
    internal static RegexBudget Start()
    {
        var budget = new RegexBudget();
        Observed.Value?.Enqueue(budget);
        return budget;
    }

    /// <summary>The backtracking matches that ran (and were charged).</summary>
    internal int Ran => Volatile.Read(ref _ran);

    /// <summary>The backtracking matches answered as PHP's <c>false</c> without running, because the budget was spent.</summary>
    internal int Refused => Volatile.Read(ref _refused);

    /// <summary>True when the run has spent its budget.</summary>
    public bool Spent => Volatile.Read(ref _remaining) <= 0;

    /// <summary>
    /// True, and counted as <see cref="Refused"/>, when the run has spent its budget: the match must not run.
    /// </summary>
    public bool Refuse()
    {
        if (!Spent)
            return false;
        Interlocked.Increment(ref _refused);
        return true;
    }

    /// <summary>Charges the time since <paramref name="startTimestamp"/> (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public void Charge(long startTimestamp)
    {
        Interlocked.Increment(ref _ran);
        Interlocked.Add(ref _remaining, -(Stopwatch.GetTimestamp() - startTimestamp));
    }
}
