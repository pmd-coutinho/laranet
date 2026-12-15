using System.Globalization;

namespace LaraNet.Data.Factories;

/// <summary>
/// What a factory's <c>Definition</c> and states see: the model's <see cref="Index"/> in its batch, the batch's
/// <see cref="Count"/>, and <see cref="Fake"/> data.
/// </summary>
public sealed class FactoryContext
{
    internal FactoryContext(int index, int count, FactoryRun run)
    {
        Index = index;
        Count = count;
        Run = run;
    }

    /// <summary>The <c>Make</c> or <c>Create</c> call this model belongs to (sequences count across it).</summary>
    internal FactoryRun Run { get; }

    /// <summary>The model's position in this <c>Make</c> or <c>Create</c> call, from 0.</summary>
    public int Index { get; }

    /// <summary>How many models this call makes (1 without <c>Count</c>).</summary>
    public int Count { get; }

    /// <summary>Fake values for a definition (a small stand-in for Laravel's <c>fake()</c>).</summary>
    public FakeData Fake => FakeData.Instance;
}

/// <summary>
/// A small stand-in for Faker (Laravel's <c>fake()</c>): words, sentences, names, unique e-mail addresses and slugs,
/// numbers and dates. For locale-aware or richer data, use a Faker library in your definition.
/// </summary>
/// <remarks>
/// <para>By default values are random, and <see cref="Unique"/>, <see cref="Email"/> and <see cref="Slug"/> carry a
/// process-wide counter, so they never repeat within a test run, even across tests running in parallel. Such data
/// cannot be replayed.</para>
/// <para><see cref="Seed"/> (Faker's <c>seed()</c>) makes it repeatable: inside the scope, for the current test's async
/// flow, every value comes from a <see cref="Random"/> seeded with the number and the unique counter starts again at 1,
/// so the same seed gives the same data on every run. <see cref="CurrentSeed"/> reports the seed, to print it when a
/// test fails. Seeded unique values only differ from each other within the scope; two seeded tests can produce the same
/// e-mail address, so do not seed tests that write unique columns of the same table at the same time.</para>
/// </remarks>
public sealed class FakeData
{
    internal static readonly FakeData Instance = new();

    private static long s_unique;
    private static readonly AsyncLocal<SeededState?> s_seeded = new();

    private sealed class SeededState(int seed)
    {
        public int Seed { get; } = seed;
        public Random Random { get; } = new(seed);
        public long Unique;
    }

    /// <summary>
    /// Makes fake data repeatable for the current async flow until the returned scope is disposed (Faker's
    /// <c>seed($n)</c>): <c>using var _ = FakeData.Seed(1234);</c> at the start of a test.
    /// </summary>
    public static IDisposable Seed(int seed)
    {
        var previous = s_seeded.Value;
        s_seeded.Value = new SeededState(seed);
        return new SeedScope(previous);
    }

    /// <summary>The seed in effect for the current async flow, or null when the data is random.</summary>
    public static int? CurrentSeed => s_seeded.Value?.Seed;

    private sealed class SeedScope(SeededState? previous) : IDisposable
    {
        public void Dispose() => s_seeded.Value = previous;
    }

    private static int Next(int maxExclusive) => Next(0, maxExclusive);

    private static int Next(int min, int maxExclusive)
    {
        if (s_seeded.Value is not { } seeded)
            return Random.Shared.Next(min, maxExclusive);
        lock (seeded)
            return seeded.Random.Next(min, maxExclusive);
    }

    private static double NextDouble()
    {
        if (s_seeded.Value is not { } seeded)
            return Random.Shared.NextDouble();
        lock (seeded)
            return seeded.Random.NextDouble();
    }

    private static readonly string[] WordList =
    [
        "lorem", "ipsum", "dolor", "sit", "amet", "consectetur", "adipiscing", "elit", "sed", "do", "eiusmod", "tempor",
        "incididunt", "ut", "labore", "et", "dolore", "magna", "aliqua", "enim", "ad", "minim", "veniam", "quis",
        "nostrud", "exercitation", "ullamco", "laboris", "nisi", "aliquip", "ex", "ea", "commodo", "consequat",
    ];

    private static readonly string[] FirstNames = ["Ada", "Grace", "Alan", "Edsger", "Barbara", "Donald", "Margaret", "Tony", "Frances", "Ken"];
    private static readonly string[] LastNames = ["Lovelace", "Hopper", "Turing", "Dijkstra", "Liskov", "Knuth", "Hamilton", "Hoare", "Allen", "Thompson"];

    private FakeData()
    {
    }

    /// <summary>
    /// A number that is different on every call in this process (Laravel's <c>fake()->unique()</c>, for any value);
    /// inside a <see cref="Seed"/> scope, different on every call in the scope.
    /// </summary>
    public long Unique() => s_seeded.Value is { } seeded ? Interlocked.Increment(ref seeded.Unique) : Interlocked.Increment(ref s_unique);

    /// <summary>One lorem ipsum word.</summary>
    public string Word() => Pick(WordList);

    /// <summary><paramref name="count"/> words separated by spaces.</summary>
    public string Words(int count = 3) => string.Join(' ', Enumerable.Range(0, count).Select(_ => Word()));

    /// <summary>A sentence of 4–8 words, capitalized, with a full stop.</summary>
    public string Sentence(int? words = null)
    {
        var text = Words(words ?? Number(4, 8));
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    /// <summary>A paragraph of 3–5 sentences.</summary>
    public string Paragraph(int? sentences = null)
        => string.Join(' ', Enumerable.Range(0, sentences ?? Number(3, 5)).Select(_ => Sentence()));

    /// <summary>A person's name.</summary>
    public string Name() => $"{Pick(FirstNames)} {Pick(LastNames)}";

    /// <summary>An e-mail address that is unique in this process, at <c>example.com</c>.</summary>
    public string Email() => $"{Pick(FirstNames).ToLowerInvariant()}.{Unique().ToString(CultureInfo.InvariantCulture)}@example.com";

    /// <summary>A lower-case, hyphenated slug that is unique in this process.</summary>
    public string Slug(int words = 3) => $"{string.Join('-', Enumerable.Range(0, words).Select(_ => Word()))}-{Unique().ToString(CultureInfo.InvariantCulture)}";

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>, both included.</summary>
    public int Number(int min = 0, int max = 100) => Next(min, max + 1);

    /// <summary>True with the given chance, in percent.</summary>
    public bool Boolean(int chanceOfTrue = 50) => Next(100) < chanceOfTrue;

    /// <summary>One of <paramref name="values"/>.</summary>
    public T Pick<T>(params T[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length == 0)
            throw new ArgumentException("Pick needs at least one value.", nameof(values));
        return values[Next(values.Length)];
    }

    /// <summary>A moment between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public DateTimeOffset DateBetween(DateTimeOffset from, DateTimeOffset to)
    {
        if (to < from)
            (from, to) = (to, from);
        var ticks = (long)(NextDouble() * (to - from).Ticks);
        return from.AddTicks(ticks);
    }
}
