using System.Globalization;
using System.Numerics;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// An exact decimal, as brick/math's <c>BigNumber::of</c> reads one (Laravel's size and <c>multiple_of</c> checks):
/// <c>[+-]digits[.digits][e[+-]digits]</c> with at least one digit. Value = <see cref="Unscaled"/> × 10^-<see cref="Scale"/>.
/// </summary>
internal readonly struct BigNumber : IComparable<BigNumber>
{
    private BigNumber(BigInteger unscaled, int scale)
    {
        Unscaled = unscaled;
        Scale = scale;
    }

    public BigInteger Unscaled { get; }

    public int Scale { get; }

    public bool IsZero => Unscaled.IsZero;

    public static BigNumber Of(long value) => new(value, 0);

    /// <summary>Parses like <c>BigNumber::of</c>; throws <see cref="FormatException"/> for anything else.</summary>
    public static BigNumber Parse(string text)
        => TryParse(text, out var number) ? number : throw new FormatException($"The given value \"{text}\" does not represent a valid number.");

    public static bool TryParse(string text, out BigNumber number)
    {
        number = default;
        var i = 0;
        var negative = false;
        if (i < text.Length && text[i] is '+' or '-')
        {
            negative = text[i] == '-';
            i++;
        }
        var digits = new System.Text.StringBuilder();
        var integral = 0;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            digits.Append(text[i++]);
            integral++;
        }
        var fractional = 0;
        if (i < text.Length && text[i] == '.')
        {
            i++;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                digits.Append(text[i++]);
                fractional++;
            }
        }
        if (integral == 0 && fractional == 0)
            return false;
        var exponent = 0L;
        if (i < text.Length && text[i] is 'e' or 'E')
        {
            i++;
            var start = i;
            if (i < text.Length && text[i] is '+' or '-')
                i++;
            var exponentStart = i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
                i++;
            if (i == exponentStart || !long.TryParse(text.AsSpan(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                return false;
        }
        if (i != text.Length)
            return false;
        var unscaled = BigInteger.Parse(digits.ToString(), CultureInfo.InvariantCulture);
        if (negative)
            unscaled = -unscaled;
        var scale = fractional - exponent;
        if (scale < 0)
        {
            if (scale < -100_000)
                return false;
            unscaled *= BigInteger.Pow(10, (int)-scale);
            scale = 0;
        }
        if (scale > 100_000)
            return false;
        number = new BigNumber(unscaled, (int)scale);
        return true;
    }

    public int CompareTo(BigNumber other)
    {
        var (a, b) = Align(this, other);
        return a.CompareTo(b);
    }

    /// <summary>brick's <c>remainder</c>: the sign follows the dividend.</summary>
    public BigNumber Remainder(BigNumber divisor)
    {
        var scale = Math.Max(Scale, divisor.Scale);
        var (a, b) = Align(this, divisor);
        return new BigNumber(BigInteger.Remainder(a, b), scale);
    }

    private static (BigInteger A, BigInteger B) Align(BigNumber x, BigNumber y)
    {
        if (x.Scale == y.Scale)
            return (x.Unscaled, y.Unscaled);
        return x.Scale > y.Scale
            ? (x.Unscaled, y.Unscaled * BigInteger.Pow(10, x.Scale - y.Scale))
            : (x.Unscaled * BigInteger.Pow(10, y.Scale - x.Scale), y.Unscaled);
    }
}
