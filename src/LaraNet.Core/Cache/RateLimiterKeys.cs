using System.Collections.Frozen;
using System.Text;

namespace LaraNet.Core.Cache;

/// <summary>
/// Laravel's <c>RateLimiter::cleanRateLimiterKey</c>: <c>preg_replace('/&amp;([a-z])[a-z]+;/i', '$1', htmlentities($key))</c>.
/// Every character with an HTML 4.01 named entity becomes the entity's first letter when the name is letters only
/// (<c>é</c> → <c>e</c>, <c>&amp;</c> → <c>a</c>, <c>&lt;</c> → <c>l</c>), or stays an entity otherwise (<c>²</c> →
/// <c>&amp;sup2;</c>); an apostrophe becomes <c>&amp;#039;</c>, as PHP's <c>ENT_QUOTES</c> does. The table is PHP's
/// (and Python's <c>html.entities.codepoint2name</c>).
/// </summary>
internal static class RateLimiterKeys
{
    public static string Clean(string key)
    {
        StringBuilder? builder = null;
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            string? replacement = c == '\'' ? "&#039;" : Entities.TryGetValue(c, out var mapped) ? mapped : null;
            if (replacement is null)
            {
                builder?.Append(c);
                continue;
            }
            builder ??= new StringBuilder(key.Length + 8).Append(key, 0, i);
            builder.Append(replacement);
        }
        return builder?.ToString() ?? key;
    }

    private static readonly FrozenDictionary<char, string> Entities = new Dictionary<char, string>
    {
        ['\u0022'] = "q", ['\u0026'] = "a", ['\u003C'] = "l", ['\u003E'] = "g", ['\u00A0'] = "n", ['\u00A1'] = "i", ['\u00A2'] = "c", ['\u00A3'] = "p",
        ['\u00A4'] = "c", ['\u00A5'] = "y", ['\u00A6'] = "b", ['\u00A7'] = "s", ['\u00A8'] = "u", ['\u00A9'] = "c", ['\u00AA'] = "o", ['\u00AB'] = "l",
        ['\u00AC'] = "n", ['\u00AD'] = "s", ['\u00AE'] = "r", ['\u00AF'] = "m", ['\u00B0'] = "d", ['\u00B1'] = "p", ['\u00B2'] = "&sup2;", ['\u00B3'] = "&sup3;",
        ['\u00B4'] = "a", ['\u00B5'] = "m", ['\u00B6'] = "p", ['\u00B7'] = "m", ['\u00B8'] = "c", ['\u00B9'] = "&sup1;", ['\u00BA'] = "o", ['\u00BB'] = "r",
        ['\u00BC'] = "&frac14;", ['\u00BD'] = "&frac12;", ['\u00BE'] = "&frac34;", ['\u00BF'] = "i", ['\u00C0'] = "A", ['\u00C1'] = "A", ['\u00C2'] = "A", ['\u00C3'] = "A",
        ['\u00C4'] = "A", ['\u00C5'] = "A", ['\u00C6'] = "A", ['\u00C7'] = "C", ['\u00C8'] = "E", ['\u00C9'] = "E", ['\u00CA'] = "E", ['\u00CB'] = "E",
        ['\u00CC'] = "I", ['\u00CD'] = "I", ['\u00CE'] = "I", ['\u00CF'] = "I", ['\u00D0'] = "E", ['\u00D1'] = "N", ['\u00D2'] = "O", ['\u00D3'] = "O",
        ['\u00D4'] = "O", ['\u00D5'] = "O", ['\u00D6'] = "O", ['\u00D7'] = "t", ['\u00D8'] = "O", ['\u00D9'] = "U", ['\u00DA'] = "U", ['\u00DB'] = "U",
        ['\u00DC'] = "U", ['\u00DD'] = "Y", ['\u00DE'] = "T", ['\u00DF'] = "s", ['\u00E0'] = "a", ['\u00E1'] = "a", ['\u00E2'] = "a", ['\u00E3'] = "a",
        ['\u00E4'] = "a", ['\u00E5'] = "a", ['\u00E6'] = "a", ['\u00E7'] = "c", ['\u00E8'] = "e", ['\u00E9'] = "e", ['\u00EA'] = "e", ['\u00EB'] = "e",
        ['\u00EC'] = "i", ['\u00ED'] = "i", ['\u00EE'] = "i", ['\u00EF'] = "i", ['\u00F0'] = "e", ['\u00F1'] = "n", ['\u00F2'] = "o", ['\u00F3'] = "o",
        ['\u00F4'] = "o", ['\u00F5'] = "o", ['\u00F6'] = "o", ['\u00F7'] = "d", ['\u00F8'] = "o", ['\u00F9'] = "u", ['\u00FA'] = "u", ['\u00FB'] = "u",
        ['\u00FC'] = "u", ['\u00FD'] = "y", ['\u00FE'] = "t", ['\u00FF'] = "y", ['\u0152'] = "O", ['\u0153'] = "o", ['\u0160'] = "S", ['\u0161'] = "s",
        ['\u0178'] = "Y", ['\u0192'] = "f", ['\u02C6'] = "c", ['\u02DC'] = "t", ['\u0391'] = "A", ['\u0392'] = "B", ['\u0393'] = "G", ['\u0394'] = "D",
        ['\u0395'] = "E", ['\u0396'] = "Z", ['\u0397'] = "E", ['\u0398'] = "T", ['\u0399'] = "I", ['\u039A'] = "K", ['\u039B'] = "L", ['\u039C'] = "M",
        ['\u039D'] = "N", ['\u039E'] = "X", ['\u039F'] = "O", ['\u03A0'] = "P", ['\u03A1'] = "R", ['\u03A3'] = "S", ['\u03A4'] = "T", ['\u03A5'] = "U",
        ['\u03A6'] = "P", ['\u03A7'] = "C", ['\u03A8'] = "P", ['\u03A9'] = "O", ['\u03B1'] = "a", ['\u03B2'] = "b", ['\u03B3'] = "g", ['\u03B4'] = "d",
        ['\u03B5'] = "e", ['\u03B6'] = "z", ['\u03B7'] = "e", ['\u03B8'] = "t", ['\u03B9'] = "i", ['\u03BA'] = "k", ['\u03BB'] = "l", ['\u03BC'] = "m",
        ['\u03BD'] = "n", ['\u03BE'] = "x", ['\u03BF'] = "o", ['\u03C0'] = "p", ['\u03C1'] = "r", ['\u03C2'] = "s", ['\u03C3'] = "s", ['\u03C4'] = "t",
        ['\u03C5'] = "u", ['\u03C6'] = "p", ['\u03C7'] = "c", ['\u03C8'] = "p", ['\u03C9'] = "o", ['\u03D1'] = "t", ['\u03D2'] = "u", ['\u03D6'] = "p",
        ['\u2002'] = "e", ['\u2003'] = "e", ['\u2009'] = "t", ['\u200C'] = "z", ['\u200D'] = "z", ['\u200E'] = "l", ['\u200F'] = "r", ['\u2013'] = "n",
        ['\u2014'] = "m", ['\u2018'] = "l", ['\u2019'] = "r", ['\u201A'] = "s", ['\u201C'] = "l", ['\u201D'] = "r", ['\u201E'] = "b", ['\u2020'] = "d",
        ['\u2021'] = "D", ['\u2022'] = "b", ['\u2026'] = "h", ['\u2030'] = "p", ['\u2032'] = "p", ['\u2033'] = "P", ['\u2039'] = "l", ['\u203A'] = "r",
        ['\u203E'] = "o", ['\u2044'] = "f", ['\u20AC'] = "e", ['\u2111'] = "i", ['\u2118'] = "w", ['\u211C'] = "r", ['\u2122'] = "t", ['\u2135'] = "a",
        ['\u2190'] = "l", ['\u2191'] = "u", ['\u2192'] = "r", ['\u2193'] = "d", ['\u2194'] = "h", ['\u21B5'] = "c", ['\u21D0'] = "l", ['\u21D1'] = "u",
        ['\u21D2'] = "r", ['\u21D3'] = "d", ['\u21D4'] = "h", ['\u2200'] = "f", ['\u2202'] = "p", ['\u2203'] = "e", ['\u2205'] = "e", ['\u2207'] = "n",
        ['\u2208'] = "i", ['\u2209'] = "n", ['\u220B'] = "n", ['\u220F'] = "p", ['\u2211'] = "s", ['\u2212'] = "m", ['\u2217'] = "l", ['\u221A'] = "r",
        ['\u221D'] = "p", ['\u221E'] = "i", ['\u2220'] = "a", ['\u2227'] = "a", ['\u2228'] = "o", ['\u2229'] = "c", ['\u222A'] = "c", ['\u222B'] = "i",
        ['\u2234'] = "&there4;", ['\u223C'] = "s", ['\u2245'] = "c", ['\u2248'] = "a", ['\u2260'] = "n", ['\u2261'] = "e", ['\u2264'] = "l", ['\u2265'] = "g",
        ['\u2282'] = "s", ['\u2283'] = "s", ['\u2284'] = "n", ['\u2286'] = "s", ['\u2287'] = "s", ['\u2295'] = "o", ['\u2297'] = "o", ['\u22A5'] = "p",
        ['\u22C5'] = "s", ['\u2308'] = "l", ['\u2309'] = "r", ['\u230A'] = "l", ['\u230B'] = "r", ['\u2329'] = "l", ['\u232A'] = "r", ['\u25CA'] = "l",
        ['\u2660'] = "s", ['\u2663'] = "c", ['\u2665'] = "h", ['\u2666'] = "d",
    }.ToFrozenDictionary();
}
