using System.Text;

namespace LaraNet.Mail.Mime;

/// <summary>
/// The syntax checks Symfony Mime makes before a value reaches a header: a MIME type is <c>type/subtype</c> tokens
/// (RFC 2045), a <c>Message-ID</c> or <c>Content-ID</c> is <c>id-left@id-right</c> (RFC 5322 3.6.4, Symfony's
/// <c>IdentificationHeader</c>), and an address is an addr-spec whose domain is sent IDN-encoded. Anything else
/// throws, so no caller value can add a header line or end the SMTP data early.
/// </summary>
internal static class MimeRules
{
    private const string TokenSpecials = "()<>@,;:\\\"/[]?=";
    private const string AText = "!#$%&'*+-/=?^_`{|}~";

    /// <summary>
    /// The longest address or id accepted: what fits on one header line (RFC 5322 2.1.1: 998 octets) with the header
    /// name and angle brackets. Addresses and ids cannot be folded, so a longer one is refused rather than written
    /// over the limit (Symfony writes it unfolded).
    /// </summary>
    public const int MaxIdentifierLength = 900;

    /// <summary>RFC 6838 4.2: a type and a subtype of at most 127 characters each.</summary>
    private const int MaxTypeLength = 127;

    /// <summary>An RFC 2045 token: printable ASCII without space or tspecials.</summary>
    public static bool IsToken(string value)
        => value.Length > 0 && value.All(static c => c > ' ' && c < 127 && TokenSpecials.IndexOf(c) < 0);

    /// <summary>Checks a MIME type (<c>type/subtype</c>); throws <see cref="ArgumentException"/> otherwise.</summary>
    public static string ContentType(string value, string parameter)
    {
        ArgumentNullException.ThrowIfNull(value, parameter);
        var slash = value.IndexOf('/');
        if (slash <= 0 || !IsToken(value[..slash]) || !IsToken(value[(slash + 1)..]) || slash > MaxTypeLength || value.Length - slash - 1 > MaxTypeLength)
            throw new ArgumentException($"The MIME type \"{Printable(value)}\" is not a valid type/subtype.", parameter);
        return value;
    }

    /// <summary>Checks a <c>Message-ID</c> or <c>Content-ID</c> (without angle brackets).</summary>
    public static string Identifier(string value, string parameter)
    {
        ArgumentNullException.ThrowIfNull(value, parameter);
        var at = value.LastIndexOf('@');
        if (at <= 0 || at == value.Length - 1 || value.Length > MaxIdentifierLength || !IsDotAtom(value[..at]) || !(IsDotAtom(value[(at + 1)..]) || IsLiteral(value[(at + 1)..])))
            throw new ArgumentException($"Email \"{Printable(value)}\" does not comply with addr-spec of RFC 2822.", parameter);
        return value;
    }

    /// <summary>Checks an addr-spec. A local part may be UTF-8 (sent with SMTPUTF8); controls are never allowed.</summary>
    public static bool IsAddress(string value)
    {
        var at = value.LastIndexOf('@');
        if (at <= 0 || at == value.Length - 1)
            return false;
        var local = value[..at];
        var domain = value[(at + 1)..];
        var localOk = local.Length >= 2 && local[0] == '"' && local[^1] == '"'
            ? IsQuotedContent(local[1..^1])
            : IsDotAtom(local, allowUtf8: true);
        return localOk && (IsLiteral(domain) || IsDotAtom(domain, allowUtf8: true)) && EncodedAddress(value).Length <= MaxIdentifierLength;
    }

    /// <summary>A host name or address literal for <c>EHLO</c> (Symfony's <c>local_domain</c>): an ASCII dot-atom or <c>[literal]</c>.</summary>
    public static bool IsDomain(string value) => IsLiteral(value) || IsDotAtom(value);

    /// <summary>
    /// The inside of an RFC 5322 quoted string: <c>"</c> and <c>\</c> only as quoted pairs (a backslash and a
    /// printable character), no controls.
    /// </summary>
    private static bool IsQuotedContent(string value)
    {
        if (value.Length == 0)
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (IsControl(c))
                return false;
            if (c == '"')
                return false;
            if (c == '\\')
            {
                if (++i >= value.Length || IsControl(value[i]))
                    return false;
            }
        }
        return true;
    }

    /// <summary>The address as sent: the domain IDN-encoded (punycode), as Symfony's <c>Address::getEncodedAddress</c>.</summary>
    public static string EncodedAddress(string address)
    {
        var at = address.LastIndexOf('@');
        var domain = address[(at + 1)..];
        if (domain.All(static c => c < 128))
            return address;
        var labels = domain.Split('.').Select(static label => label.All(static c => c < 128)
            ? label
            : "xn--" + Punycode(label.ToLowerInvariant()));
        return address[..(at + 1)] + string.Join('.', labels);
    }

    private static bool IsDotAtom(string value, bool allowUtf8 = false)
    {
        if (value.Length == 0 || value[0] == '.' || value[^1] == '.' || value.Contains("..", StringComparison.Ordinal))
            return false;
        return value.All(c => char.IsAsciiLetterOrDigit(c) || c == '.' || AText.IndexOf(c) >= 0 || (allowUtf8 && c >= 0xA0 && !char.IsWhiteSpace(c)));
    }

    private static bool IsLiteral(string value)
        => value.Length > 2 && value[0] == '[' && value[^1] == ']' && value[1..^1].All(static c => c > ' ' && c < 127 && c is not '[' and not ']' and not '\\');

    private static bool IsControl(char c) => c < ' ' || (c >= 127 && c < 0xA0);

    /// <summary>The value with controls shown as escapes, for an error message.</summary>
    private static string Printable(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (IsControl(c))
                builder.Append("\\x").Append(((int)c).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            else
                builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>RFC 3492 Punycode of one label (no invariant-globalization dependency, unlike <c>IdnMapping</c>).</summary>
    internal static string Punycode(string label)
    {
        const int Base = 36, TMin = 1, TMax = 26, Skew = 38, Damp = 700, InitialBias = 72, InitialN = 128;
        var codePoints = new List<int>();
        for (var i = 0; i < label.Length; i++)
        {
            var cp = char.ConvertToUtf32(label, i);
            if (char.IsHighSurrogate(label[i]))
                i++;
            codePoints.Add(cp);
        }
        var output = new StringBuilder();
        foreach (var cp in codePoints.Where(static cp => cp < 128))
            output.Append((char)cp);
        var basic = output.Length;
        var handled = basic;
        if (basic > 0)
            output.Append('-');
        int n = InitialN, delta = 0, bias = InitialBias;
        while (handled < codePoints.Count)
        {
            var m = codePoints.Where(cp => cp >= n).Min();
            delta += (m - n) * (handled + 1);
            n = m;
            foreach (var cp in codePoints)
            {
                if (cp < n)
                    delta++;
                if (cp != n)
                    continue;
                var q = delta;
                for (var k = Base; ; k += Base)
                {
                    var t = k <= bias ? TMin : k >= bias + TMax ? TMax : k - bias;
                    if (q < t)
                        break;
                    output.Append(Digit(t + (q - t) % (Base - t)));
                    q = (q - t) / (Base - t);
                }
                output.Append(Digit(q));
                bias = Adapt(delta, handled + 1, handled == basic);
                delta = 0;
                handled++;
            }
            delta++;
            n++;
        }
        return output.ToString();

        static char Digit(int d) => (char)(d < 26 ? 'a' + d : '0' + d - 26);

        static int Adapt(int delta, int points, bool first)
        {
            delta = first ? delta / Damp : delta / 2;
            delta += delta / points;
            var k = 0;
            while (delta > (Base - TMin) * TMax / 2)
            {
                delta /= Base - TMin;
                k += Base;
            }
            return k + (Base - TMin + 1) * delta / (delta + Skew);
        }
    }
}
