namespace LaraNet.Core.Cache;

/// <summary>
/// How long a cache entry lives: Laravel's <c>$ttl</c> argument. An <see cref="int"/> is seconds, a
/// <see cref="TimeSpan"/> an interval and a <see cref="DateTimeOffset"/> an absolute expiry; all three convert
/// implicitly, so <c>PutAsync("key", value, 60)</c>, <c>PutAsync("key", value, TimeSpan.FromMinutes(5))</c> and
/// <c>PutAsync("key", value, now.AddHours(1))</c> all work. A null <see cref="Ttl"/> means forever.
/// </summary>
/// <remarks>
/// <see cref="ToSeconds"/> follows Laravel's <c>Repository::getSeconds</c>: an interval or an absolute time rounds up
/// to whole seconds, and a negative result is 0. Stores keep whole seconds, as Laravel's do.
/// </remarks>
public readonly struct Ttl : IEquatable<Ttl>
{
    private enum Kind : byte { Seconds, Interval, Until }

    private readonly Kind _kind;
    private readonly long _seconds;
    private readonly TimeSpan _interval;
    private readonly DateTimeOffset _until;

    private Ttl(Kind kind, long seconds, TimeSpan interval, DateTimeOffset until)
    {
        _kind = kind;
        _seconds = seconds;
        _interval = interval;
        _until = until;
    }

    public static Ttl FromSeconds(long seconds) => new(Kind.Seconds, seconds, default, default);

    public static Ttl For(TimeSpan interval) => new(Kind.Interval, 0, interval, default);

    public static Ttl Until(DateTimeOffset expiresAt) => new(Kind.Until, 0, default, expiresAt);

    public static implicit operator Ttl(int seconds) => FromSeconds(seconds);

    public static implicit operator Ttl(long seconds) => FromSeconds(seconds);

    public static implicit operator Ttl(TimeSpan interval) => For(interval);

    public static implicit operator Ttl(DateTimeOffset expiresAt) => Until(expiresAt);

    /// <summary>Whole seconds from now, never negative, capped at <see cref="int.MaxValue"/>.</summary>
    public int ToSeconds(TimeProvider time)
    {
        double seconds = _kind switch
        {
            Kind.Seconds => _seconds,
            Kind.Interval => Math.Ceiling(_interval.TotalMilliseconds / 1000d),
            _ => Math.Ceiling((_until - time.GetUtcNow()).TotalMilliseconds / 1000d)
        };
        return seconds <= 0 ? 0 : seconds >= int.MaxValue ? int.MaxValue : (int)seconds;
    }

    public bool Equals(Ttl other)
        => _kind == other._kind && _seconds == other._seconds && _interval == other._interval && _until == other._until;

    public override bool Equals(object? obj) => obj is Ttl other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_kind, _seconds, _interval, _until);

    public static bool operator ==(Ttl left, Ttl right) => left.Equals(right);

    public static bool operator !=(Ttl left, Ttl right) => !left.Equals(right);

    public override string ToString() => _kind switch
    {
        Kind.Seconds => $"{_seconds}s",
        Kind.Interval => _interval.ToString(),
        _ => _until.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
    };
}
