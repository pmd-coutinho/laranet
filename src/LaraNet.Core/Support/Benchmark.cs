using System.Globalization;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Illuminate\Support\Benchmark</c>: measures execution time in milliseconds using
/// <see cref="TimeProvider"/> (default <see cref="TimeProvider.System"/>, backed by high-resolution
/// <see cref="System.Diagnostics.Stopwatch"/> ticks).
/// </summary>
public static class Benchmark
{
    /// <summary>
    /// <c>Benchmark::measure($callback, $iterations = 1)</c>: runs <paramref name="callback"/>
    /// <paramref name="iterations"/> times and returns the average duration in milliseconds.
    /// </summary>
    public static double Measure(Action callback, int iterations = 1, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations), "Iterations must be at least 1.");
        var provider = clock ?? TimeProvider.System;
        var totalMs = 0d;
        for (var i = 0; i < iterations; i++)
        {
            var start = provider.GetTimestamp();
            callback();
            totalMs += provider.GetElapsedTime(start).TotalMilliseconds;
        }
        return totalMs / iterations;
    }

    /// <summary>
    /// <c>Benchmark::measure([...$callbacks], $iterations = 1)</c>: measures each callback and returns the average
    /// milliseconds in input order.
    /// </summary>
    public static List<double> Measure(IReadOnlyList<Action> callbacks, int iterations = 1, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        var results = new List<double>(callbacks.Count);
        foreach (var cb in callbacks)
            results.Add(Measure(cb, iterations, clock));
        return results;
    }

    /// <summary>
    /// <c>Benchmark::measure(['a' => ..., 'b' => ...], $iterations = 1)</c>: measures each named callback and returns
    /// the average milliseconds keyed by name.
    /// </summary>
    public static OrderedDictionary<string, double> Measure(IReadOnlyDictionary<string, Action> callbacks, int iterations = 1, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        var results = new OrderedDictionary<string, double>(callbacks.Count);
        foreach (var (name, cb) in callbacks)
            results[name] = Measure(cb, iterations, clock);
        return results;
    }

    /// <summary>Asynchronous <see cref="Measure(Action, int, TimeProvider?)"/>.</summary>
    public static async Task<double> MeasureAsync(Func<Task> callback, int iterations = 1, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(iterations), "Iterations must be at least 1.");
        var provider = clock ?? TimeProvider.System;
        var totalMs = 0d;
        for (var i = 0; i < iterations; i++)
        {
            var start = provider.GetTimestamp();
            await callback().ConfigureAwait(false);
            totalMs += provider.GetElapsedTime(start).TotalMilliseconds;
        }
        return totalMs / iterations;
    }

    /// <summary>Asynchronous <see cref="Measure(IReadOnlyDictionary{string, Action}, int, TimeProvider?)"/>.</summary>
    public static async Task<OrderedDictionary<string, double>> MeasureAsync(IReadOnlyDictionary<string, Func<Task>> callbacks, int iterations = 1, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callbacks);
        var results = new OrderedDictionary<string, double>(callbacks.Count);
        foreach (var (name, cb) in callbacks)
            results[name] = await MeasureAsync(cb, iterations, clock).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// <c>Benchmark::value($callback)</c>: runs <paramref name="callback"/> once and returns both its result and
    /// elapsed milliseconds.
    /// </summary>
    public static (T Result, double Milliseconds) Value<T>(Func<T> callback, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var provider = clock ?? TimeProvider.System;
        var start = provider.GetTimestamp();
        var result = callback();
        var elapsed = provider.GetElapsedTime(start).TotalMilliseconds;
        return (result, elapsed);
    }

    /// <summary>Asynchronous <see cref="Value{T}(Func{T}, TimeProvider?)"/>.</summary>
    public static async Task<(T Result, double Milliseconds)> ValueAsync<T>(Func<Task<T>> callback, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var provider = clock ?? TimeProvider.System;
        var start = provider.GetTimestamp();
        var result = await callback().ConfigureAwait(false);
        var elapsed = provider.GetElapsedTime(start).TotalMilliseconds;
        return (result, elapsed);
    }

    /// <summary>Formats a measured duration as Laravel's <c>Benchmark::dd</c> prints it (<c>number_format($ms, 3).'ms'</c>, e.g. <c>"1,234.568ms"</c>).</summary>
    public static string Format(double milliseconds)
        => string.Create(CultureInfo.InvariantCulture, $"{milliseconds:N3}ms");
}
