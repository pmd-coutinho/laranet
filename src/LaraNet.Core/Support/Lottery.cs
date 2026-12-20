using System.Security.Cryptography;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Lottery</c>: <c>Lottery.Odds(1, 20).Winner(() => ...).Loser(() => ...).Choose()</c>. The draw uses the
/// operating system's secure random generator. A test can force results with <see cref="AlwaysWin"/>,
/// <see cref="AlwaysLose"/>, <see cref="Fix"/> and <see cref="ForceResultWithSequence"/> (per async flow, so parallel tests do not
/// interfere).
/// </summary>
public sealed class Lottery
{
    private static readonly AsyncLocal<Func<double, int?, bool>?> ResultFactory = new();

    private readonly double _chances;
    private readonly int? _outOf;

    private Lottery(double chances, int? outOf)
    {
        if (outOf is null && chances > 1)
            throw new ArgumentException("Lottery chances must be a fraction of 1 or a pair like 1 in 20.", nameof(chances));
        if (outOf is not null && chances > outOf)
            throw new ArgumentException("Lottery chances cannot be greater than the total.", nameof(chances));
        if (chances < 0 || outOf is <= 0)
            throw new ArgumentException("Lottery odds must be positive.", nameof(chances));
        _chances = chances;
        _outOf = outOf;
    }

    /// <summary><c>Lottery::odds($chances, $outOf)</c>: <c>Odds(1, 20)</c> is one in twenty.</summary>
    public static Lottery Odds(double chances, int? outOf = null) => new(chances, outOf);

    /// <summary>One draw: true when it wins.</summary>
    public bool Wins() => (ResultFactory.Value ?? Draw)(_chances, _outOf);

    /// <summary><c>choose()</c> with no callbacks: whether it won.</summary>
    public bool Choose() => Wins();

    /// <summary><c>choose($times)</c>: that many draws.</summary>
    public List<bool> Choose(int times) => [.. Enumerable.Range(0, times).Select(_ => Wins())];

    /// <summary><c>winner($callback)</c>.</summary>
    public Lottery<T> Winner<T>(Func<T> callback) => new Lottery<T>(this).Winner(callback);

    /// <summary><c>loser($callback)</c>.</summary>
    public Lottery<T> Loser<T>(Func<T> callback) => new Lottery<T>(this).Loser(callback);

    /// <summary>Runs <paramref name="winner"/> or <paramref name="loser"/> by the draw (Laravel's <c>__invoke</c>).</summary>
    public T Choose<T>(Func<T> winner, Func<T> loser) => Wins() ? winner() : loser();

    private static bool Draw(double chances, int? outOf)
        => outOf is null
            ? RandomNumberGenerator.GetInt32(int.MaxValue) / (double)int.MaxValue <= chances
            : RandomNumberGenerator.GetInt32(1, outOf.Value + 1) <= chances;

    /// <summary><c>Lottery::alwaysWin()</c>: every draw wins (until <see cref="DetermineResultNormally"/>); with a callback, only inside it.</summary>
    public static void AlwaysWin(Action? callback = null) => Force(static (_, _) => true, callback);

    /// <summary><c>Lottery::alwaysLose()</c>.</summary>
    public static void AlwaysLose(Action? callback = null) => Force(static (_, _) => false, callback);

    /// <summary><c>Lottery::fix($sequence)</c> / <c>forceResultWithSequence</c>: the results in turn; a draw past the end throws.</summary>
    public static void Fix(IReadOnlyList<bool> sequence, Action? callback = null) => ForceResultWithSequence(sequence, callback);

    /// <summary><c>Lottery::forceResultWithSequence($sequence)</c>.</summary>
    public static void ForceResultWithSequence(IReadOnlyList<bool> sequence, Action? callback = null)
    {
        var next = 0;
        Force((_, _) => next < sequence.Count ? sequence[next++] : throw new InvalidOperationException("Lottery result sequence is empty."), callback);
    }

    /// <summary><c>Lottery::setResultFactory($factory)</c>.</summary>
    public static void SetResultFactory(Func<double, int?, bool> factory) => ResultFactory.Value = factory;

    /// <summary><c>Lottery::determineResultNormally()</c>.</summary>
    public static void DetermineResultNormally() => ResultFactory.Value = null;

    /// <summary><c>Lottery::determineResultsNormally()</c>.</summary>
    public static void DetermineResultsNormally() => ResultFactory.Value = null;

    private static void Force(Func<double, int?, bool> factory, Action? callback)
    {
        var previous = ResultFactory.Value;
        ResultFactory.Value = factory;
        if (callback is null)
            return;
        try
        {
            callback();
        }
        finally
        {
            ResultFactory.Value = previous;
        }
    }
}

/// <summary>A <see cref="Lottery"/> with winner and loser callbacks that return a <typeparamref name="T"/>.</summary>
public sealed class Lottery<T>
{
    private readonly Lottery _lottery;
    private Func<T>? _winner;
    private Func<T>? _loser;

    internal Lottery(Lottery lottery) => _lottery = lottery;

    /// <summary><c>winner($callback)</c>.</summary>
    public Lottery<T> Winner(Func<T> callback)
    {
        _winner = callback;
        return this;
    }

    /// <summary><c>loser($callback)</c>.</summary>
    public Lottery<T> Loser(Func<T> callback)
    {
        _loser = callback;
        return this;
    }

    /// <summary><c>choose()</c>: the winner's result, or the loser's (the default of <typeparamref name="T"/> when there is none).</summary>
    public T? Choose() => _lottery.Wins() ? (_winner is null ? default : _winner()) : (_loser is null ? default : _loser());

    /// <summary><c>choose($times)</c>.</summary>
    public List<T?> Choose(int times) => [.. Enumerable.Range(0, times).Select(_ => Choose())];
}
