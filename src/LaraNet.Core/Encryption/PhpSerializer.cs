using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using LaraNet.Core.Pagination;

namespace LaraNet.Core.Encryption;

/// <summary>
/// PHP's <c>serialize</c> and <c>unserialize</c> for a safe subset of values: <c>null</c>, booleans, 64-bit integers,
/// floats, UTF-8 strings and arrays of them (<see cref="PhpArray"/>). Objects, custom serialization, enums and
/// references are refused, so a payload can never make LaraNet build a PHP or .NET object: the class of bug behind
/// Laravel's CVE-2018-15133 cannot happen here, even with a valid MAC.
/// </summary>
public static class PhpSerializer
{
    /// <summary>The deepest array nesting <see cref="Unserialize"/> reads.</summary>
    public const int MaxDepth = 64;

    /// <summary>The longest input <see cref="Unserialize"/> reads: 16 MiB.</summary>
    public const int MaxInputBytes = 16 * 1024 * 1024;

    /// <summary>The most array entries, over every nested array, <see cref="Unserialize"/> reads: one million.</summary>
    public const int MaxEntries = 1_000_000;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// <c>serialize($value)</c>. <paramref name="value"/> is null, a <see cref="bool"/>, an integer, a floating-point
    /// number, a <see cref="string"/>, a <see cref="PhpArray"/>, a dictionary with string or integer keys, or a list; nested
    /// values follow the same rules. Anything else throws <see cref="ArgumentException"/>.
    /// </summary>
    public static byte[] Serialize(object? value)
    {
        var output = new ArrayBufferWriter<byte>(64);
        Write(output, value, 0);
        return output.WrittenSpan.ToArray();
    }

    /// <summary>
    /// <c>unserialize($bytes)</c> for the safe subset: returns null, <see cref="bool"/>, <see cref="long"/>,
    /// <see cref="double"/>, <see cref="string"/> or <see cref="PhpArray"/>. Throws <see cref="FormatException"/> for
    /// anything else, including trailing bytes and strings that are not UTF-8.
    /// </summary>
    public static object? Unserialize(ReadOnlySpan<byte> bytes)
    {
        // Bounds on the work hostile input can cause: arrays are indexed (linear in the entries), and the input and
        // the entry count are capped, so a few MiB cannot hold a core.
        if (bytes.Length > MaxInputBytes)
            throw new FormatException($"The serialized value is longer than {MaxInputBytes} bytes.");
        var position = 0;
        var entries = 0;
        var value = Read(bytes, ref position, 0, ref entries);
        if (position != bytes.Length)
            throw new FormatException($"Unexpected data at offset {position} after the serialized value.");
        return value;
    }

    // ---------------------------------------------------------------- writing

    private static void Write(ArrayBufferWriter<byte> output, object? value, int depth)
    {
        if (depth > MaxDepth)
            throw new ArgumentException($"The value is nested deeper than {MaxDepth} levels.", nameof(value));
        switch (value)
        {
            case null:
                Ascii(output, "N;");
                return;
            case bool b:
                Ascii(output, b ? "b:1;" : "b:0;");
                return;
            case long l: WriteInteger(output, l); return;
            case int i: WriteInteger(output, i); return;
            case short s: WriteInteger(output, s); return;
            case sbyte sb: WriteInteger(output, sb); return;
            case byte by: WriteInteger(output, by); return;
            case ushort us: WriteInteger(output, us); return;
            case uint ui: WriteInteger(output, ui); return;
            case ulong ul:
                if (ul > long.MaxValue)
                    throw new ArgumentException($"{ul} does not fit a PHP integer (64-bit, signed).", nameof(value));
                WriteInteger(output, (long)ul);
                return;
            case double d:
                Ascii(output, "d:" + FormatDouble(d) + ";");
                return;
            case float f:
                Ascii(output, "d:" + FormatDouble(f) + ";");
                return;
            case decimal m:
                Ascii(output, "d:" + FormatDouble((double)m) + ";");
                return;
            case string text:
                WriteString(output, text);
                return;
            case char c:
                WriteString(output, c.ToString());
                return;
            case PhpArray array:
                WriteArray(output, array, depth);
                return;
            case IDictionary dictionary:
            {
                var array = new PhpArray();
                foreach (DictionaryEntry entry in dictionary)
                    array.Set(Key(entry.Key), entry.Value);
                WriteArray(output, array, depth);
                return;
            }
            case IEnumerable<KeyValuePair<string, object?>> pairs:
            {
                var array = new PhpArray();
                foreach (var (key, item) in pairs)
                    array.Set(key, item);
                WriteArray(output, array, depth);
                return;
            }
            case IEnumerable sequence:
            {
                var array = new PhpArray();
                foreach (var item in sequence)
                    array.Append(item);
                WriteArray(output, array, depth);
                return;
            }
            default:
                throw new ArgumentException(
                    $"A {value.GetType().Name} cannot be serialized for PHP. Encrypt null, a bool, a number, a string, a PhpArray, a dictionary or a list, " +
                    "or serialize the object to JSON yourself and use EncryptString.", nameof(value));
        }
    }

    private static object Key(object? key) => key switch
    {
        string s => s,
        long or int or short or sbyte or byte or ushort or uint => Convert.ToInt64(key, CultureInfo.InvariantCulture),
        _ => throw new ArgumentException($"A PHP array key is a string or an integer, not a {key?.GetType().Name ?? "null"}."),
    };

    private static void WriteInteger(ArrayBufferWriter<byte> output, long value)
        => Ascii(output, "i:" + value.ToString(CultureInfo.InvariantCulture) + ";");

    private static void WriteString(ArrayBufferWriter<byte> output, string text)
    {
        var length = Encoding.UTF8.GetByteCount(text);
        Ascii(output, "s:" + length.ToString(CultureInfo.InvariantCulture) + ":\"");
        var span = output.GetSpan(length);
        Encoding.UTF8.GetBytes(text, span);
        output.Advance(length);
        Ascii(output, "\";");
    }

    private static void WriteArray(ArrayBufferWriter<byte> output, PhpArray array, int depth)
    {
        Ascii(output, "a:" + array.Count.ToString(CultureInfo.InvariantCulture) + ":{");
        foreach (var (key, item) in array)
        {
            if (key is long n)
                WriteInteger(output, n);
            else
                WriteString(output, (string)key);
            Write(output, item, depth + 1);
        }
        Ascii(output, "}");
    }

    private static void Ascii(ArrayBufferWriter<byte> output, string text)
    {
        var span = output.GetSpan(text.Length);
        for (var i = 0; i < text.Length; i++)
            span[i] = (byte)text[i];
        output.Advance(text.Length);
    }

    /// <summary>
    /// A double as PHP's <c>serialize</c> writes it with <c>serialize_precision = -1</c>: the shortest digits that read
    /// back to the same value, in <c>zend_gcvt</c>'s layout with 17 digits of precision (<c>1.0E+17</c>, <c>1.0E-5</c>,
    /// <c>0.0001</c>, <c>-0</c>, <c>INF</c>, <c>NAN</c>).
    /// </summary>
    public static string FormatDouble(double value)
    {
        if (double.IsNaN(value))
            return "NAN";
        if (double.IsPositiveInfinity(value))
            return "INF";
        if (double.IsNegativeInfinity(value))
            return "-INF";

        var negative = double.IsNegative(value);
        var (digits, decpt) = ShortestDigits(Math.Abs(value));
        var builder = new StringBuilder(32);
        if (negative)
            builder.Append('-');

        const int precision = 17;
        if (decpt < 0 ? decpt < -3 : decpt > precision)
        {
            // Exponential: d.ddddE+x (a lone digit gets ".0").
            var exponent = decpt - 1;
            builder.Append(digits[0]).Append('.');
            builder.Append(digits.Length > 1 ? digits.AsSpan(1) : "0");
            builder.Append('E').Append(exponent < 0 ? '-' : '+').Append(Math.Abs(exponent).ToString(CultureInfo.InvariantCulture));
        }
        else if (decpt <= 0)
        {
            builder.Append("0.");
            builder.Append('0', -decpt);
            builder.Append(digits);
        }
        else
        {
            for (var i = 0; i < decpt; i++)
                builder.Append(i < digits.Length ? digits[i] : '0');
            if (digits.Length > decpt)
                builder.Append('.').Append(digits.AsSpan(decpt));
        }
        return builder.ToString();
    }

    // The shortest round-trip digits (no leading or trailing zeros) and the position of the decimal point, as
    // zend_dtoa's mode 0 returns them. .NET's "R" format is the shortest round-trip form since .NET Core 3.0.
    private static (string Digits, int DecimalPoint) ShortestDigits(double value)
    {
        if (value == 0)
            return ("0", 1);
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var exponent = 0;
        var e = text.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            text = text[..e];
        }
        var dot = text.IndexOf('.');
        var integerPart = dot < 0 ? text : text[..dot];
        var fraction = dot < 0 ? string.Empty : text[(dot + 1)..];
        var all = integerPart + fraction;
        var decpt = integerPart.Length + exponent;
        var leading = 0;
        while (leading < all.Length - 1 && all[leading] == '0')
            leading++;
        all = all[leading..];
        decpt -= leading;
        all = all.TrimEnd('0');
        return (all.Length == 0 ? "0" : all, decpt);
    }

    // ---------------------------------------------------------------- reading

    private static object? Read(ReadOnlySpan<byte> bytes, ref int position, int depth, ref int entries)
    {
        if (position >= bytes.Length)
            throw Malformed(position);
        var type = bytes[position];
        switch (type)
        {
            case (byte)'N':
                Expect(bytes, ref position, "N;"u8);
                return null;
            case (byte)'b':
            {
                Expect(bytes, ref position, "b:"u8);
                if (position >= bytes.Length || bytes[position] is not ((byte)'0' or (byte)'1'))
                    throw Malformed(position);
                var value = bytes[position] == (byte)'1';
                position++;
                Expect(bytes, ref position, ";"u8);
                return value;
            }
            case (byte)'i':
            {
                Expect(bytes, ref position, "i:"u8);
                var token = Until(bytes, ref position, (byte)';');
                if (!IsInteger(token) || !long.TryParse(Encoding.ASCII.GetString(token), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
                    throw Malformed(position);
                return number;
            }
            case (byte)'d':
            {
                Expect(bytes, ref position, "d:"u8);
                var token = Encoding.ASCII.GetString(Until(bytes, ref position, (byte)';'));
                return token switch
                {
                    "NAN" => double.NaN,
                    "INF" => double.PositiveInfinity,
                    "-INF" => double.NegativeInfinity,
                    _ when IsFloat(token) && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
                    _ => throw Malformed(position),
                };
            }
            case (byte)'s':
                return ReadString(bytes, ref position);
            case (byte)'a':
            {
                if (depth >= MaxDepth)
                    throw new FormatException($"The serialized value is nested deeper than {MaxDepth} levels.");
                Expect(bytes, ref position, "a:"u8);
                var count = ReadLength(bytes, ref position);
                if (count > MaxEntries - entries)
                    throw new FormatException($"The serialized value holds more than {MaxEntries} array entries.");
                entries += count;
                Expect(bytes, ref position, ":{"u8);
                var array = new PhpArray();
                for (var i = 0; i < count; i++)
                {
                    if (position >= bytes.Length)
                        throw Malformed(position);
                    object key = bytes[position] switch
                    {
                        (byte)'i' => (long)Read(bytes, ref position, depth + 1, ref entries)!,
                        (byte)'s' => ReadString(bytes, ref position),
                        _ => throw Malformed(position),
                    };
                    array.Set(key, Read(bytes, ref position, depth + 1, ref entries));
                }
                Expect(bytes, ref position, "}"u8);
                return array;
            }
            case (byte)'O' or (byte)'C' or (byte)'E' or (byte)'r' or (byte)'R' or (byte)'S' or (byte)'o':
                throw new NotSupportedException(
                    $"The serialized value holds '{(char)type}:' at offset {position}: objects, enums, references and escaped strings are refused.");
            default:
                throw Malformed(position);
        }
    }

    private static string ReadString(ReadOnlySpan<byte> bytes, ref int position)
    {
        Expect(bytes, ref position, "s:"u8);
        var length = ReadLength(bytes, ref position);
        Expect(bytes, ref position, ":\""u8);
        if (length > bytes.Length - position)
            throw Malformed(position);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes.Slice(position, length));
        }
        catch (DecoderFallbackException)
        {
            throw new FormatException($"The string at offset {position} is not UTF-8.");
        }
        position += length;
        Expect(bytes, ref position, "\";"u8);
        return text;
    }

    private static int ReadLength(ReadOnlySpan<byte> bytes, ref int position)
    {
        var start = position;
        long length = 0;
        while (position < bytes.Length && bytes[position] is >= (byte)'0' and <= (byte)'9')
        {
            length = length * 10 + (bytes[position] - '0');
            if (length > int.MaxValue)
                throw Malformed(start);
            position++;
        }
        if (position == start)
            throw Malformed(start);
        return (int)length;
    }

    private static ReadOnlySpan<byte> Until(ReadOnlySpan<byte> bytes, ref int position, byte terminator)
    {
        var rest = bytes[position..];
        var end = rest.IndexOf(terminator);
        if (end < 0)
            throw Malformed(position);
        position += end + 1;
        return rest[..end];
    }

    private static void Expect(ReadOnlySpan<byte> bytes, ref int position, ReadOnlySpan<byte> expected)
    {
        if (!bytes[position..].StartsWith(expected))
            throw Malformed(position);
        position += expected.Length;
    }

    private static bool IsInteger(ReadOnlySpan<byte> token)
    {
        var start = token.Length > 0 && token[0] is (byte)'+' or (byte)'-' ? 1 : 0;
        if (token.Length == start)
            return false;
        foreach (var b in token[start..])
        {
            if (b is < (byte)'0' or > (byte)'9')
                return false;
        }
        return true;
    }

    // PHP's d: grammar: [+-]? (digits | digits "." digits? | "." digits) ([eE] [+-]? digits)?
    private static bool IsFloat(string token)
    {
        var i = 0;
        if (i < token.Length && token[i] is '+' or '-')
            i++;
        var digitsBefore = 0;
        while (i < token.Length && char.IsAsciiDigit(token[i])) { i++; digitsBefore++; }
        var digitsAfter = 0;
        if (i < token.Length && token[i] == '.')
        {
            i++;
            while (i < token.Length && char.IsAsciiDigit(token[i])) { i++; digitsAfter++; }
        }
        if (digitsBefore + digitsAfter == 0)
            return false;
        if (i < token.Length && token[i] is 'e' or 'E')
        {
            i++;
            if (i < token.Length && token[i] is '+' or '-')
                i++;
            var exponentDigits = 0;
            while (i < token.Length && char.IsAsciiDigit(token[i])) { i++; exponentDigits++; }
            if (exponentDigits == 0)
                return false;
        }
        return i == token.Length;
    }

    private static FormatException Malformed(int position) => new($"The serialized value is malformed at offset {position}.");
}
