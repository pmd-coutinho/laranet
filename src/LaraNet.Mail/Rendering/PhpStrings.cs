// Ported from PHP (ext/standard), PHP License 3.01, Copyright (c) The PHP Group.
// See THIRD-PARTY-NOTICES.md.
using System.Globalization;
using System.Text;

namespace LaraNet.Mail.Rendering;

/// <summary>PHP string functions the Markdown mail text part depends on, ported from <c>ext/standard</c>.</summary>
internal static class PhpStrings
{
    /// <summary>
    /// <c>strip_tags($text)</c> with no allowed tags (<c>php_strip_tags_ex</c>): tags, comments, <c>&lt;!...&gt;</c>
    /// and <c>&lt;?...?&gt;</c> blocks are removed; a <c>&lt;</c> followed by whitespace is text.
    /// </summary>
    public static string StripTags(string text)
    {
        var output = new StringBuilder(text.Length);
        var state = 0;
        var depth = 0;
        var inQuote = '\0';
        var lc = '\0';
        var br = 0;
        var isXml = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var previous = i > 0 ? text[i - 1] : '\0';
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            switch (state)
            {
                case 0:
                    if (c == '<')
                    {
                        if (IsSpace(next))
                        {
                            output.Append(c);
                            break;
                        }
                        lc = '<';
                        state = 1;
                        break;
                    }
                    if (c == '\0')
                        break;
                    output.Append(c);
                    break;

                case 1:
                    switch (c)
                    {
                        case '\0':
                            break;
                        case '<':
                            if (inQuote != '\0')
                                break;
                            if (IsSpace(next))
                                break;
                            depth++;
                            break;
                        case '>':
                            if (depth > 0)
                            {
                                depth--;
                                break;
                            }
                            if (inQuote != '\0')
                                break;
                            lc = '>';
                            if (isXml && previous == '-')
                                break;
                            inQuote = '\0';
                            state = 0;
                            isXml = false;
                            break;
                        case '"' or '\'':
                            if (i != 0 && (inQuote == '\0' || c == inQuote))
                                inQuote = inQuote != '\0' ? '\0' : c;
                            break;
                        case '!':
                            if (previous == '<')
                            {
                                state = 3;
                                lc = c;
                            }
                            break;
                        case '?':
                            if (previous == '<')
                            {
                                br = 0;
                                state = 2;
                            }
                            break;
                    }
                    break;

                case 2:
                    switch (c)
                    {
                        case '(':
                            if (lc != '"' && lc != '\'')
                            {
                                lc = '(';
                                br++;
                            }
                            break;
                        case ')':
                            if (lc != '"' && lc != '\'')
                            {
                                lc = ')';
                                br--;
                            }
                            break;
                        case '>':
                            if (depth > 0)
                            {
                                depth--;
                                break;
                            }
                            if (inQuote != '\0')
                                break;
                            if (br == 0 && lc != '"' && previous == '?')
                            {
                                inQuote = '\0';
                                state = 0;
                            }
                            break;
                        case '"' or '\'':
                            if (previous != '\\')
                            {
                                if (lc == c)
                                    lc = '\0';
                                else if (lc != '\\')
                                    lc = c;
                            }
                            if (i != 0 && previous != '\\' && (inQuote == '\0' || c == inQuote))
                                inQuote = inQuote != '\0' ? '\0' : c;
                            break;
                        case 'l' or 'L':
                            if (i >= 4 && string.Compare(text, i - 4, "<?xm", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                            {
                                state = 1;
                                isXml = true;
                            }
                            break;
                    }
                    break;

                case 3:
                    switch (c)
                    {
                        case '>':
                            if (depth > 0)
                            {
                                depth--;
                                break;
                            }
                            if (inQuote != '\0')
                                break;
                            inQuote = '\0';
                            state = 0;
                            break;
                        case '"' or '\'':
                            if (i != 0 && previous != '\\' && (inQuote == '\0' || c == inQuote))
                                inQuote = inQuote != '\0' ? '\0' : c;
                            break;
                        case '-':
                            if (i >= 2 && previous == '-' && text[i - 2] == '!')
                                state = 4;
                            break;
                        case 'E' or 'e':
                            if (i > 6 && string.Compare(text, i - 6, "doctyp", 0, 6, StringComparison.OrdinalIgnoreCase) == 0)
                                state = 1;
                            break;
                    }
                    break;

                case 4:
                    if (c == '>' && i >= 2 && previous == '-' && text[i - 2] == '-')
                    {
                        inQuote = '\0';
                        state = 0;
                    }
                    break;
            }
        }
        return output.ToString();
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    /// <summary>
    /// <c>html_entity_decode($text, ENT_QUOTES, 'UTF-8')</c>: HTML 4.01 named references and numeric references
    /// (each needing its semicolon) are decoded; anything else stays as written.
    /// </summary>
    public static string HtmlEntityDecode(string text)
    {
        var amp = text.IndexOf('&');
        if (amp < 0)
            return text;
        var output = new StringBuilder(text.Length);
        output.Append(text, 0, amp);
        var i = amp;
        while (i < text.Length)
        {
            var c = text[i];
            if (c != '&' || i + 3 > text.Length)
            {
                output.Append(c);
                i++;
                continue;
            }
            if (text[i + 1] == '#')
            {
                var j = i + 2;
                var hex = j < text.Length && text[j] is 'x' or 'X';
                if (hex)
                    j++;
                var start = j;
                while (j < text.Length && (hex ? char.IsAsciiHexDigit(text[j]) : char.IsAsciiDigit(text[j])))
                    j++;
                if (j > start && j < text.Length && text[j] == ';' && j - start <= (hex ? 6 : 7)
                    && int.TryParse(text.AsSpan(start, j - start), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                    && IsAllowedHtml401(code))
                {
                    output.Append(char.ConvertFromUtf32(code));
                    i = j + 1;
                    continue;
                }
            }
            else
            {
                var j = i + 1;
                while (j < text.Length && char.IsAsciiLetterOrDigit(text[j]))
                    j++;
                if (j > i + 1 && j < text.Length && text[j] == ';' && Html401.TryGetValue(text[(i + 1)..j], out var value))
                {
                    output.Append(value);
                    i = j + 1;
                    continue;
                }
            }
            output.Append(c);
            i++;
        }
        return output.ToString();
    }

    private static bool IsAllowedHtml401(int code)
        => code is >= 0x20 and <= 0x7E or 0x0A or 0x09 or 0x0D or (>= 0xA0 and <= 0xD7FF)
            || (code is >= 0xE000 and <= 0x10FFFF && (code & 0xFFFF) < 0xFFFE && code is < 0xFDD0 or > 0xFDEF);

    /// <summary>PHP's <c>ents_html401.txt</c>: the 253 entities of HTML 4.01 (no <c>&amp;apos;</c>).</summary>
    private static readonly Dictionary<string, string> Html401 = BuildHtml401();

    private static Dictionary<string, string> BuildHtml401()
    {
        const string names =
            "nbsp iexcl cent pound curren yen brvbar sect uml copy ordf laquo not shy reg macr deg plusmn sup2 sup3 acute micro "
            + "para middot cedil sup1 ordm raquo frac14 frac12 frac34 iquest Agrave Aacute Acirc Atilde Auml Aring AElig Ccedil "
            + "Egrave Eacute Ecirc Euml Igrave Iacute Icirc Iuml ETH Ntilde Ograve Oacute Ocirc Otilde Ouml times Oslash Ugrave "
            + "Uacute Ucirc Uuml Yacute THORN szlig agrave aacute acirc atilde auml aring aelig ccedil egrave eacute ecirc euml "
            + "igrave iacute icirc iuml eth ntilde ograve oacute ocirc otilde ouml divide oslash ugrave uacute ucirc uuml yacute "
            + "thorn yuml fnof Alpha Beta Gamma Delta Epsilon Zeta Eta Theta Iota Kappa Lambda Mu Nu Xi Omicron Pi Rho Sigma Tau "
            + "Upsilon Phi Chi Psi Omega alpha beta gamma delta epsilon zeta eta theta iota kappa lambda mu nu xi omicron pi rho "
            + "sigmaf sigma tau upsilon phi chi psi omega thetasym upsih piv bull hellip prime Prime oline frasl weierp image real "
            + "trade alefsym larr uarr rarr darr harr crarr lArr uArr rArr dArr hArr forall part exist empty nabla isin notin ni "
            + "prod sum minus lowast radic prop infin ang and or cap cup int there4 sim cong asymp ne equiv le ge sub sup nsub "
            + "sube supe oplus otimes perp sdot lceil rceil lfloor rfloor lang rang loz spades clubs hearts diams quot amp lt gt "
            + "OElig oelig Scaron scaron Yuml circ tilde ensp emsp thinsp zwnj zwj lrm rlm ndash mdash lsquo rsquo sbquo ldquo "
            + "rdquo bdquo dagger Dagger permil lsaquo rsaquo euro";
        var table = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names.Split(' '))
            table[name] = HtmlEntityTable.Entities[name].Value;
        // HTML 4.01's angle brackets are U+2329 and U+232A; HTML5 moved them to U+27E8 and U+27E9.
        table["lang"] = "〈";
        table["rang"] = "〉";
        return table;
    }
}
