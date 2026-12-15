using System.Text.RegularExpressions;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// Laravel's <c>validateUuid</c> and <c>Str::isUuid</c>. Without a version, the hyphenated hexadecimal pattern. With
/// one, ramsey/uuid's parsing (an optional <c>urn:</c>/<c>uuid:</c> prefix, optional braces, hyphens all or none),
/// then nil, max or the RFC 9562 version (a UUID with another variant or version has none).
/// </summary>
internal static class UuidValidation
{
    private static readonly Regex Plain = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex Encoded = new(
        @"\A(?:urn:)?(?:uuid:)?(\{)?([0-9a-f]{8})(-?)([0-9a-f]{4})\3([0-9a-f]{4})\3([0-9a-f]{4})\3([0-9a-f]{12})(?(1)\})\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static bool IsUuid(string value, string? versionParameter)
    {
        if (versionParameter is null)
            return Plain.IsMatch(value);

        var match = Encoded.Match(value.ToLowerInvariant());
        if (!match.Success)
            return false;
        var hex = match.Groups[2].Value + match.Groups[4].Value + match.Groups[5].Value + match.Groups[6].Value + match.Groups[7].Value;
        var bytes = Convert.FromHexString(hex);
        var isNil = bytes.All(static b => b == 0);
        var isMax = bytes.All(static b => b == 0xFF);

        if (versionParameter == "max")
            return isMax;
        var version = PhpIntCast(versionParameter);
        if (version == 0)
            return isNil;
        if (isNil || isMax)
            return false;
        // Rfc4122\Fields: the RFC variant (10xx) and a version from 1 to 8; otherwise ramsey falls back to a
        // nonstandard UUID whose version is null.
        if ((bytes[8] & 0xC0) != 0x80)
            return false;
        var actual = bytes[6] >> 4;
        return actual is >= 1 and <= 8 && actual == version;
    }

    /// <summary>PHP's <c>(int)</c> cast of a string: the leading integer, or 0.</summary>
    private static long PhpIntCast(string value)
    {
        var text = value.TrimStart(' ', '\t', '\n', '\r', '\v', '\f');
        var end = 0;
        if (end < text.Length && text[end] is '+' or '-')
            end++;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
            end++;
        return long.TryParse(text.AsSpan(0, end), out var result) ? result : 0;
    }
}
