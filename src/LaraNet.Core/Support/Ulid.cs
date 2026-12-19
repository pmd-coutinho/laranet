using System.Security.Cryptography;

namespace LaraNet.Core.Support;

/// <summary>
/// A ULID (Symfony's <c>Ulid</c>, which Laravel's <c>Str::ulid</c> returns): 48 bits of Unix milliseconds and 80 random
/// bits, written as 26 Crockford base32 characters. Within one millisecond the random part is incremented, so ULIDs
/// from one process sort in creation order.
/// </summary>
public readonly struct Ulid : IEquatable<Ulid>, IComparable<Ulid>, ISpanFormattable
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private readonly UInt128 _value;

    private Ulid(UInt128 value) => _value = value;

    private static readonly Lock Gate = new();
    private static long s_lastTime = -1;
    private static UInt128 s_lastRandom;

    /// <summary>A new ULID for now, from the operating system's secure random generator.</summary>
    public static Ulid NewUlid() => Generate(DateTimeOffset.UtcNow, explicitTime: false);

    /// <summary>A new ULID for <paramref name="time"/> (Laravel's <c>Str::ulid($time)</c>). An explicit past or future timestamp is honoured verbatim.</summary>
    public static Ulid NewUlid(DateTimeOffset time) => Generate(time, explicitTime: true);

    private static Ulid Generate(DateTimeOffset time, bool explicitTime)
    {
        var milliseconds = time.ToUnixTimeMilliseconds();
        if (milliseconds < 0 || milliseconds > 0xFFFFFFFFFFFF)
            throw new ArgumentOutOfRangeException(nameof(time), "A ULID's time is 48 bits of Unix milliseconds.");
        lock (Gate)
        {
            UInt128 random;
            if (!explicitTime && milliseconds < s_lastTime)
                milliseconds = s_lastTime; // the clock stepped back: keep the order
            if (milliseconds == s_lastTime && s_lastRandom < (UInt128.One << 80) - 1)
            {
                random = s_lastRandom + 1;
            }
            else
            {
                if (!explicitTime && milliseconds == s_lastTime)
                    milliseconds++; // the random part is exhausted for this millisecond
                Span<byte> bytes = stackalloc byte[10];
                RandomNumberGenerator.Fill(bytes);
                random = 0;
                foreach (var b in bytes)
                    random = (random << 8) | b;
            }
            if (!explicitTime || milliseconds >= s_lastTime)
            {
                s_lastTime = milliseconds;
                s_lastRandom = random;
            }
            return new Ulid(((UInt128)(ulong)milliseconds << 80) | random);
        }
    }

    /// <summary>The time encoded in the ULID.</summary>
    public DateTimeOffset Time => DateTimeOffset.FromUnixTimeMilliseconds((long)(ulong)(_value >> 80));

    /// <summary>The ULID's 16 bytes.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[16];
        for (var i = 15; i >= 0; i--)
            bytes[i] = (byte)(_value >> ((15 - i) * 8));
        return bytes;
    }

    /// <summary>The same 128 bits as a UUID (Symfony's <c>toRfc4122</c>).</summary>
    public Guid ToGuid() => new(ToBytes(), bigEndian: true);

    /// <summary>The 26-character Crockford base32 form, upper case.</summary>
    public string ToBase32() => ToString();

    /// <summary>The 26-character form in lower case (Laravel's <c>Str::ulid()</c> is cast with <c>strtolower</c> in factories).</summary>
    public string ToLowerString() => ToString().ToLowerInvariant();

    /// <inheritdoc/>
    public override string ToString()
    {
        Span<char> chars = stackalloc char[26];
        TryFormat(chars, out _, default, null);
        return new string(chars);
    }

    /// <inheritdoc/>
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    /// <inheritdoc/>
    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        if (destination.Length < 26)
        {
            charsWritten = 0;
            return false;
        }
        var value = _value;
        for (var i = 25; i >= 0; i--)
        {
            destination[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        charsWritten = 26;
        return true;
    }

    /// <summary>Parses a ULID (either case; the first character is at most 7 so 128 bits are not exceeded).</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out Ulid ulid)
    {
        ulid = default;
        if (text.Length != 26 || text[0] > '7')
            return false;
        UInt128 value = 0;
        foreach (var c in text)
        {
            var index = Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (index < 0)
                return false;
            value = (value << 5) | (uint)index;
        }
        ulid = new Ulid(value);
        return true;
    }

    /// <summary>Parses a ULID or throws <see cref="FormatException"/>.</summary>
    public static Ulid Parse(string text)
        => TryParse(text, out var ulid) ? ulid : throw new FormatException("Invalid ULID: \"" + text + "\".");

    /// <inheritdoc/>
    public bool Equals(Ulid other) => _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Ulid other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _value.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(Ulid other) => _value.CompareTo(other._value);

    /// <summary>Equality.</summary>
    public static bool operator ==(Ulid left, Ulid right) => left.Equals(right);

    /// <summary>Inequality.</summary>
    public static bool operator !=(Ulid left, Ulid right) => !left.Equals(right);

    /// <summary>The 26-character form.</summary>
    public static implicit operator string(Ulid ulid) => ulid.ToString();
}
