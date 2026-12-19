using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Support;

/// <summary>
/// Laravel's <c>Stringable</c>: an immutable fluent string. Every method returns a new instance and delegates to
/// <see cref="Str"/>, so both give the same answers. Conditional methods (<c>When*</c>) take typed callbacks.
/// </summary>
public sealed class Stringable : IEquatable<Stringable>, IComparable<Stringable>
{
    internal Stringable(string value) => Value = value;

    /// <summary>The wrapped string (<c>$str->value()</c> / <c>toString()</c>).</summary>
    public string Value { get; }

    /// <inheritdoc/>
    public override string ToString() => Value;

    /// <summary><c>toString()</c>.</summary>
    public string ToStringValue() => Value;

    /// <summary>The string.</summary>
    public static implicit operator string(Stringable value) => value.Value;

    /// <inheritdoc/>
    public bool Equals(Stringable? other) => other is not null && Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Stringable other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Value.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(Stringable? other) => string.CompareOrdinal(Value, other?.Value);

    private Stringable New(string value) => ReferenceEquals(value, Value) ? this : new Stringable(value);

    // ---------------------------------------------------------------------------------------------- slicing

    /// <summary><c>after</c>.</summary>
    public Stringable After(string search) => New(Str.After(Value, search));

    /// <summary><c>afterLast</c>.</summary>
    public Stringable AfterLast(string search) => New(Str.AfterLast(Value, search));

    /// <summary><c>before</c>.</summary>
    public Stringable Before(string search) => New(Str.Before(Value, search));

    /// <summary><c>beforeLast</c>.</summary>
    public Stringable BeforeLast(string search) => New(Str.BeforeLast(Value, search));

    /// <summary><c>between</c>.</summary>
    public Stringable Between(string from, string to) => New(Str.Between(Value, from, to));

    /// <summary><c>betweenFirst</c>.</summary>
    public Stringable BetweenFirst(string from, string to) => New(Str.BetweenFirst(Value, from, to));

    /// <summary><c>charAt</c>: the code point, or null.</summary>
    public string? CharAt(int index) => Str.CharAt(Value, index);

    /// <summary><c>chopStart</c>.</summary>
    public Stringable ChopStart(params IEnumerable<string> needles) => New(Str.ChopStart(Value, needles));

    /// <summary><c>chopEnd</c>.</summary>
    public Stringable ChopEnd(params IEnumerable<string> needles) => New(Str.ChopEnd(Value, needles));

    /// <summary><c>substr</c>.</summary>
    public Stringable Substr(int start, int? length = null) => New(Str.Substr(Value, start, length));

    /// <summary><c>take</c>.</summary>
    public Stringable Take(int limit) => New(Str.Take(Value, limit));

    /// <summary><c>limit</c>.</summary>
    public Stringable Limit(int limit = 100, string end = "...", bool preserveWords = false) => New(Str.Limit(Value, limit, end, preserveWords));

    /// <summary><c>words</c>.</summary>
    public Stringable Words(int words = 100, string end = "...") => New(Str.Words(Value, words, end));

    /// <summary><c>mask</c>.</summary>
    public Stringable Mask(string character, int index, int? length = null) => New(Str.Mask(Value, character, index, length));

    /// <summary><c>excerpt</c>.</summary>
    public string? Excerpt(string phrase = "", int radius = 100, string omission = "...") => Str.Excerpt(Value, phrase, radius, omission);

    /// <summary><c>substrCount</c>.</summary>
    public int SubstrCount(string needle, int offset = 0, int? length = null) => Str.SubstrCount(Value, needle, offset, length);

    /// <summary><c>substrReplace</c>.</summary>
    public Stringable SubstrReplace(string replace, int offset = 0, int? length = null) => New(Str.SubstrReplace(Value, replace, offset, length));

    /// <summary><c>position</c>.</summary>
    public int? Position(string needle, int offset = 0) => Str.Position(Value, needle, offset);

    /// <summary><c>length</c>.</summary>
    public int Length() => Str.Length(Value);

    /// <summary><c>wordCount</c>.</summary>
    public int WordCount(string? characters = null) => Str.WordCount(Value, characters);

    /// <summary><c>wordWrap</c>.</summary>
    public Stringable WordWrap(int characters = 75, string @break = "\n", bool cutLongWords = false) => New(Str.WordWrap(Value, characters, @break, cutLongWords));

    /// <summary><c>explode</c>.</summary>
    public Collection<int, string> Explode(string delimiter, int limit = int.MaxValue)
    {
        if (delimiter.Length == 0)
            throw new ArgumentException("The delimiter must not be empty.", nameof(delimiter));
        return Collection.Make(limit == int.MaxValue ? Value.Split(delimiter) : Value.Split(delimiter, limit));
    }

    /// <summary><c>split</c>: a regular expression, or a chunk size when <paramref name="pattern"/> is a number.</summary>
    public Collection<int, string> Split(string pattern, int limit = -1)
    {
        var regex = PhpRegex.Get(pattern);
        if (regex is null)
            return new Collection<int, string>();
        var parts = limit > 0 ? regex.Split(Value, limit) : regex.Split(Value);
        return Collection.Make(parts.Where(p => p.Length > 0));
    }

    /// <summary><c>split</c> by length: chunks of <paramref name="length"/> code points.</summary>
    public Collection<int, string> Split(int length)
    {
        var runes = Mb.Runes(Value);
        var chunks = new List<string>();
        for (var i = 0; i < runes.Length; i += length)
            chunks.Add(Mb.FromRunes(runes.AsSpan(i, Math.Min(length, runes.Length - i))));
        return Collection.Make(chunks);
    }

    /// <summary><c>ucsplit</c>.</summary>
    public Collection<int, string> Ucsplit() => Collection.Make(Str.Ucsplit(Value));

    /// <summary><c>scan</c>: a small <c>sscanf</c> for <c>%s</c>, <c>%d</c> and <c>%f</c>.</summary>
    public Collection<int, object?> Scan(string format)
    {
        var results = new List<object?>();
        var v = 0;
        for (var f = 0; f < format.Length; f++)
        {
            if (format[f] == '%' && f + 1 < format.Length)
            {
                var kind = format[++f];
                while (v < Value.Length && char.IsWhiteSpace(Value[v]))
                    v++;
                var start = v;
                switch (kind)
                {
                    case 'd':
                        if (v < Value.Length && Value[v] is '-' or '+')
                            v++;
                        while (v < Value.Length && char.IsAsciiDigit(Value[v]))
                            v++;
                        results.Add(v > start && long.TryParse(Value.AsSpan(start, v - start), out var l) ? l : null);
                        break;
                    case 'f':
                        while (v < Value.Length && (char.IsAsciiDigit(Value[v]) || Value[v] is '.' or '-' or '+'))
                            v++;
                        results.Add(v > start && double.TryParse(Value.AsSpan(start, v - start), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null);
                        break;
                    default:
                        while (v < Value.Length && !char.IsWhiteSpace(Value[v]))
                            v++;
                        results.Add(v > start ? Value[start..v] : null);
                        break;
                }
            }
            else if (v < Value.Length && Value[v] == format[f])
                v++;
            else if (!char.IsWhiteSpace(format[f]))
                break;
        }
        return Collection.Make(results);
    }

    // ---------------------------------------------------------------------------------------------- appending

    /// <summary><c>append</c>.</summary>
    public Stringable Append(params string[] values) => New(Value + string.Concat(values));

    /// <summary><c>prepend</c>.</summary>
    public Stringable Prepend(params string[] values) => New(string.Concat(values) + Value);

    /// <summary><c>newLine</c>.</summary>
    public Stringable NewLine(int count = 1) => New(Value + new string('\n', count));

    /// <summary><c>finish</c>.</summary>
    public Stringable Finish(string cap) => New(Str.Finish(Value, cap));

    /// <summary><c>start</c>.</summary>
    public Stringable Start(string prefix) => New(Str.Start(Value, prefix));

    /// <summary><c>wrap</c>.</summary>
    public Stringable Wrap(string before, string? after = null) => New(Str.Wrap(Value, before, after));

    /// <summary><c>unwrap</c>.</summary>
    public Stringable Unwrap(string before, string? after = null) => New(Str.Unwrap(Value, before, after));

    /// <summary><c>padBoth</c>.</summary>
    public Stringable PadBoth(int length, string pad = " ") => New(Str.PadBoth(Value, length, pad));

    /// <summary><c>padLeft</c>.</summary>
    public Stringable PadLeft(int length, string pad = " ") => New(Str.PadLeft(Value, length, pad));

    /// <summary><c>padRight</c>.</summary>
    public Stringable PadRight(int length, string pad = " ") => New(Str.PadRight(Value, length, pad));

    /// <summary><c>repeat</c>.</summary>
    public Stringable Repeat(int times) => New(Str.Repeat(Value, times));

    // ---------------------------------------------------------------------------------------------- case

    /// <summary><c>camel</c>.</summary>
    public Stringable Camel() => New(Str.Camel(Value));

    /// <summary><c>studly</c>.</summary>
    public Stringable Studly() => New(Str.Studly(Value));

    /// <summary><c>pascal</c>.</summary>
    public Stringable Pascal() => New(Str.Pascal(Value));

    /// <summary><c>snake</c>.</summary>
    public Stringable Snake(string delimiter = "_") => New(Str.Snake(Value, delimiter));

    /// <summary><c>kebab</c>.</summary>
    public Stringable Kebab() => New(Str.Kebab(Value));

    /// <summary><c>lower</c>.</summary>
    public Stringable Lower() => New(Str.Lower(Value));

    /// <summary><c>upper</c>.</summary>
    public Stringable Upper() => New(Str.Upper(Value));

    /// <summary><c>title</c>.</summary>
    public Stringable Title() => New(Str.Title(Value));

    /// <summary><c>headline</c>.</summary>
    public Stringable Headline() => New(Str.Headline(Value));

    /// <summary><c>initials</c>.</summary>
    public Stringable Initials(bool capitalize = false) => New(Str.Initials(Value, capitalize));

    /// <summary><c>apa</c>.</summary>
    public Stringable Apa() => New(Str.Apa(Value));

    /// <summary><c>convertCase</c>.</summary>
    public Stringable ConvertCase(CaseMode mode = CaseMode.Fold) => New(Str.ConvertCase(Value, mode));

    /// <summary><c>lcfirst</c>.</summary>
    public Stringable Lcfirst() => New(Str.Lcfirst(Value));

    /// <summary><c>ucfirst</c>.</summary>
    public Stringable Ucfirst() => New(Str.Ucfirst(Value));

    /// <summary><c>ucwords</c>.</summary>
    public Stringable Ucwords(string separators = " \t\r\n\f\v") => New(Str.Ucwords(Value, separators));

    /// <summary><c>plural</c>.</summary>
    public Stringable Plural(long count = 2, bool prependCount = false) => New(Str.Plural(Value, count, prependCount));

    /// <summary><c>pluralStudly</c>.</summary>
    public Stringable PluralStudly(long count = 2) => New(Str.PluralStudly(Value, count));

    /// <summary><c>pluralPascal</c>.</summary>
    public Stringable PluralPascal(long count = 2) => New(Str.PluralPascal(Value, count));

    /// <summary><c>singular</c>.</summary>
    public Stringable Singular() => New(Str.Singular(Value));

    /// <summary><c>slug</c>.</summary>
    public Stringable Slug(string separator = "-", string? language = "en", IReadOnlyDictionary<string, string>? dictionary = null)
        => New(Str.Slug(Value, separator, language, dictionary));

    /// <summary><c>ascii</c>.</summary>
    public Stringable Ascii(string language = "en") => New(Str.Ascii(Value, language));

    /// <summary><c>transliterate</c>.</summary>
    public Stringable Transliterate(string unknown = "?") => New(Str.Transliterate(Value, unknown));

    // ---------------------------------------------------------------------------------------------- trimming and replacing

    /// <summary><c>trim</c>.</summary>
    public Stringable Trim(string? characters = null) => New(Str.Trim(Value, characters));

    /// <summary><c>ltrim</c>.</summary>
    public Stringable Ltrim(string? characters = null) => New(Str.Ltrim(Value, characters));

    /// <summary><c>rtrim</c>.</summary>
    public Stringable Rtrim(string? characters = null) => New(Str.Rtrim(Value, characters));

    /// <summary><c>squish</c>.</summary>
    public Stringable Squish() => New(Str.Squish(Value));

    /// <summary><c>deduplicate</c>.</summary>
    public Stringable Deduplicate(string character = " ") => New(Str.Deduplicate(Value, character));

    /// <summary><c>stripTags</c>.</summary>
    public Stringable StripTags(string? allowedTags = null) => New(Str.StripTags(Value, allowedTags));

    /// <summary><c>numbers</c>.</summary>
    public Stringable Numbers() => New(Str.Numbers(Value));

    /// <summary><c>reverse</c>.</summary>
    public Stringable Reverse() => New(Str.Reverse(Value));

    /// <summary><c>replace</c>.</summary>
    public Stringable Replace(string search, string replace, bool caseSensitive = true) => New(Str.Replace(search, replace, Value, caseSensitive));

    /// <summary><c>replace</c> with arrays.</summary>
    public Stringable Replace(IReadOnlyList<string> search, IReadOnlyList<string> replace, bool caseSensitive = true) => New(Str.Replace(search, replace, Value, caseSensitive));

    /// <summary><c>replaceArray</c>.</summary>
    public Stringable ReplaceArray(string search, IEnumerable<string> replace) => New(Str.ReplaceArray(search, replace, Value));

    /// <summary><c>replaceFirst</c>.</summary>
    public Stringable ReplaceFirst(string search, string replace) => New(Str.ReplaceFirst(search, replace, Value));

    /// <summary><c>replaceStart</c>.</summary>
    public Stringable ReplaceStart(string search, string replace) => New(Str.ReplaceStart(search, replace, Value));

    /// <summary><c>replaceLast</c>.</summary>
    public Stringable ReplaceLast(string search, string replace) => New(Str.ReplaceLast(search, replace, Value));

    /// <summary><c>replaceEnd</c>.</summary>
    public Stringable ReplaceEnd(string search, string replace) => New(Str.ReplaceEnd(search, replace, Value));

    /// <summary><c>replaceMatches</c>.</summary>
    public Stringable ReplaceMatches(string pattern, string replace, int limit = -1) => New(Str.ReplaceMatches(pattern, replace, Value, limit));

    /// <summary><c>replaceMatches</c> with a callback.</summary>
    public Stringable ReplaceMatches(string pattern, Func<Match, string> replace, int limit = -1) => New(Str.ReplaceMatches(pattern, replace, Value, limit));

    /// <summary><c>remove</c>.</summary>
    public Stringable Remove(string search, bool caseSensitive = true) => New(Str.Remove(search, Value, caseSensitive));

    /// <summary><c>swap</c>.</summary>
    public Stringable Swap(IReadOnlyDictionary<string, string> map) => New(Str.Swap(map, Value));

    // ---------------------------------------------------------------------------------------------- tests

    /// <summary><c>contains</c>.</summary>
    public bool Contains(string needle, bool ignoreCase = false) => Str.Contains(Value, needle, ignoreCase);

    /// <summary><c>contains</c> any of.</summary>
    public bool Contains(IEnumerable<string> needles, bool ignoreCase = false) => Str.Contains(Value, needles, ignoreCase);

    /// <summary><c>containsAll</c>.</summary>
    public bool ContainsAll(IEnumerable<string> needles, bool ignoreCase = false) => Str.ContainsAll(Value, needles, ignoreCase);

    /// <summary><c>doesntContain</c>.</summary>
    public bool DoesntContain(string needle, bool ignoreCase = false) => Str.DoesntContain(Value, needle, ignoreCase);

    /// <summary><c>startsWith</c>.</summary>
    public bool StartsWith(string needle) => Str.StartsWith(Value, needle);

    /// <summary><c>startsWith</c> any of.</summary>
    public bool StartsWith(IEnumerable<string> needles) => Str.StartsWith(Value, needles);

    /// <summary><c>doesntStartWith</c>.</summary>
    public bool DoesntStartWith(string needle) => Str.DoesntStartWith(Value, needle);

    /// <summary><c>endsWith</c>.</summary>
    public bool EndsWith(string needle) => Str.EndsWith(Value, needle);

    /// <summary><c>endsWith</c> any of.</summary>
    public bool EndsWith(IEnumerable<string> needles) => Str.EndsWith(Value, needles);

    /// <summary><c>doesntEndWith</c>.</summary>
    public bool DoesntEndWith(string needle) => Str.DoesntEndWith(Value, needle);

    /// <summary><c>exactly</c>.</summary>
    public bool Exactly(string value) => Value == value;

    /// <summary><c>exactly</c> with another Stringable.</summary>
    public bool Exactly(Stringable value) => Value == value.Value;

    /// <summary><c>is</c>.</summary>
    public bool Is(string pattern, bool ignoreCase = false) => Str.Is(pattern, Value, ignoreCase);

    /// <summary><c>is</c> any of.</summary>
    public bool Is(IEnumerable<string> patterns, bool ignoreCase = false) => Str.Is(patterns, Value, ignoreCase);

    /// <summary><c>isAscii</c>.</summary>
    public bool IsAscii() => Str.IsAscii(Value);

    /// <summary><c>isJson</c>.</summary>
    public bool IsJson() => Str.IsJson(Value);

    /// <summary><c>isUrl</c>.</summary>
    public bool IsUrl(IEnumerable<string>? protocols = null) => StrUrl.IsUrl(Value, protocols);

    /// <summary><c>isUuid</c>.</summary>
    public bool IsUuid(int? version = null) => Str.IsUuid(Value, version);

    /// <summary><c>isUlid</c>.</summary>
    public bool IsUlid() => Str.IsUlid(Value);

    /// <summary><c>isEmpty</c>.</summary>
    public bool IsEmpty() => Value.Length == 0;

    /// <summary><c>isNotEmpty</c>.</summary>
    public bool IsNotEmpty() => Value.Length > 0;

    /// <summary><c>isMatch</c>.</summary>
    public bool IsMatch(string pattern) => Str.IsMatch(pattern, Value);

    /// <summary><c>isMatch</c> any of.</summary>
    public bool IsMatch(IEnumerable<string> patterns) => Str.IsMatch(patterns, Value);

    /// <summary><c>test</c> (an alias of <c>isMatch</c>).</summary>
    public bool Test(string pattern) => IsMatch(pattern);

    /// <summary><c>match</c>.</summary>
    public Stringable Match(string pattern) => New(Str.Match(pattern, Value));

    /// <summary><c>matchAll</c>.</summary>
    public Collection<int, string> MatchAll(string pattern) => Str.MatchAll(pattern, Value);

    // ---------------------------------------------------------------------------------------------- conditionals

    /// <summary><c>when</c>.</summary>
    public Stringable When(bool condition, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => condition ? callback(this) : @default?.Invoke(this) ?? this;

    /// <summary><c>unless</c>.</summary>
    public Stringable Unless(bool condition, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(!condition, callback, @default);

    /// <summary><c>whenContains</c>.</summary>
    public Stringable WhenContains(string needle, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(Contains(needle), callback, @default);

    /// <summary><c>whenContainsAll</c>.</summary>
    public Stringable WhenContainsAll(IEnumerable<string> needles, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(ContainsAll(needles), callback, @default);

    /// <summary><c>whenEmpty</c>.</summary>
    public Stringable WhenEmpty(Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(IsEmpty(), callback, @default);

    /// <summary><c>whenNotEmpty</c>.</summary>
    public Stringable WhenNotEmpty(Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(IsNotEmpty(), callback, @default);

    /// <summary><c>whenEndsWith</c>.</summary>
    public Stringable WhenEndsWith(string needle, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(EndsWith(needle), callback, @default);

    /// <summary><c>whenDoesntEndWith</c>.</summary>
    public Stringable WhenDoesntEndWith(string needle, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(DoesntEndWith(needle), callback, @default);

    /// <summary><c>whenStartsWith</c>.</summary>
    public Stringable WhenStartsWith(string needle, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(StartsWith(needle), callback, @default);

    /// <summary><c>whenDoesntStartWith</c>.</summary>
    public Stringable WhenDoesntStartWith(string needle, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(DoesntStartWith(needle), callback, @default);

    /// <summary><c>whenExactly</c>.</summary>
    public Stringable WhenExactly(string value, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(Exactly(value), callback, @default);

    /// <summary><c>whenNotExactly</c>.</summary>
    public Stringable WhenNotExactly(string value, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(!Exactly(value), callback, @default);

    /// <summary><c>whenIs</c>.</summary>
    public Stringable WhenIs(string pattern, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(Is(pattern), callback, @default);

    /// <summary><c>whenIsAscii</c>.</summary>
    public Stringable WhenIsAscii(Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(IsAscii(), callback, @default);

    /// <summary><c>whenIsUuid</c>.</summary>
    public Stringable WhenIsUuid(Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(IsUuid(), callback, @default);

    /// <summary><c>whenIsUlid</c>.</summary>
    public Stringable WhenIsUlid(Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(IsUlid(), callback, @default);

    /// <summary><c>whenTest</c>.</summary>
    public Stringable WhenTest(string pattern, Func<Stringable, Stringable> callback, Func<Stringable, Stringable>? @default = null)
        => When(Test(pattern), callback, @default);

    // ---------------------------------------------------------------------------------------------- paths, conversion

    /// <summary><c>basename</c> (PHP's, so <c>\</c> is not a separator).</summary>
    public Stringable Basename(string? suffix = null)
    {
        var trimmed = Value.TrimEnd('/');
        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        if (suffix is { Length: > 0 } && name.EndsWith(suffix, StringComparison.Ordinal) && name != suffix)
            name = name[..^suffix.Length];
        return New(name);
    }

    /// <summary><c>dirname</c>.</summary>
    public Stringable Dirname(int levels = 1)
    {
        var path = Value;
        for (var i = 0; i < levels; i++)
        {
            var trimmed = path.TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            path = slash < 0 ? "." : slash == 0 ? "/" : trimmed[..slash].TrimEnd('/');
            if (path.Length == 0)
                path = "/";
        }
        return New(path);
    }

    /// <summary><c>classBasename</c>: the last segment of a name with <c>\</c> or <c>.</c> separators.</summary>
    public Stringable ClassBasename() => New(Value[(Math.Max(Value.LastIndexOf('\\'), Value.LastIndexOf('.')) + 1)..]);

    /// <summary><c>toBase64</c>.</summary>
    public Stringable ToBase64() => New(Str.ToBase64(Value));

    /// <summary><c>fromBase64</c>: null when invalid.</summary>
    public Stringable? FromBase64(bool strict = false) => Str.FromBase64(Value, strict) is { } decoded ? new Stringable(decoded) : null;

    /// <summary><c>hash</c> with <c>md5</c>, <c>sha1</c>, <c>sha256</c>, <c>sha384</c>, <c>sha512</c> or <c>xxh128</c>, as lower-case hex.</summary>
    public Stringable Hash(string algorithm)
    {
        var bytes = Encoding.UTF8.GetBytes(Value);
        byte[] hash = algorithm.ToLowerInvariant() switch
        {
            "md5" => MD5.HashData(bytes),
            "sha1" => SHA1.HashData(bytes),
            "sha256" => SHA256.HashData(bytes),
            "sha384" => SHA384.HashData(bytes),
            "sha512" => SHA512.HashData(bytes),
            "xxh128" => System.IO.Hashing.XxHash128.Hash(bytes),
            _ => throw new ArgumentException("Unsupported hash algorithm: " + algorithm, nameof(algorithm)),
        };
        return New(Convert.ToHexStringLower(algorithm.Equals("xxh128", StringComparison.OrdinalIgnoreCase) ? hash : hash));
    }

    /// <summary><c>toInteger</c>: PHP's <c>intval</c> (leading digits; 0 when there are none).</summary>
    public long ToInteger(int @base = 10)
    {
        var trimmed = Value.TrimStart();
        var end = 0;
        if (end < trimmed.Length && trimmed[end] is '-' or '+')
            end++;
        while (end < trimmed.Length && char.IsAsciiDigit(trimmed[end]))
            end++;
        return long.TryParse(trimmed.AsSpan(0, end), out var result) ? result : 0;
    }

    /// <summary><c>toFloat</c>.</summary>
    public double ToFloat()
    {
        var trimmed = Value.TrimStart();
        var end = 0;
        if (end < trimmed.Length && trimmed[end] is '-' or '+')
            end++;
        while (end < trimmed.Length && (char.IsAsciiDigit(trimmed[end]) || trimmed[end] == '.'))
            end++;
        return double.TryParse(trimmed.AsSpan(0, end), System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : 0;
    }

    /// <summary><c>toBoolean</c>: <c>1</c>, <c>true</c>, <c>on</c> and <c>yes</c> (any case).</summary>
    public bool ToBoolean() => Value.ToLowerInvariant() is "1" or "true" or "on" or "yes";

    /// <summary><c>toUri</c>: an absolute <see cref="Uri"/>, or null.</summary>
    public Uri? ToUri() => Uri.TryCreate(Value, UriKind.Absolute, out var uri) ? uri : null;

    /// <summary><c>toDate</c>: parsed with the invariant culture (Carbon's free-form parsing is not provided), or null.</summary>
    public DateTimeOffset? ToDate(string? format = null)
        => (format is null
            ? DateTimeOffset.TryParse(Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            : DateTimeOffset.TryParseExact(Value, format, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out parsed))
            ? parsed
            : null;

    /// <summary><c>markdown</c>.</summary>
    public Stringable Markdown(MarkdownOptions? options = null) => New(Support.Markdown.ToHtml(Value, options));

    /// <summary><c>inlineMarkdown</c>.</summary>
    public Stringable InlineMarkdown(MarkdownOptions? options = null) => New(Support.Markdown.ToInlineHtml(Value, options));

    // ---------------------------------------------------------------------------------------------- generic

    /// <summary><c>pipe</c>: passes the Stringable to a callback and returns its result.</summary>
    public TResult Pipe<TResult>(Func<Stringable, TResult> callback) => callback(this);

    /// <summary><c>tap</c>.</summary>
    public Stringable Tap(Action<Stringable> callback)
    {
        callback(this);
        return this;
    }

    /// <summary><c>explode</c>-free access to characters by code point (<c>$str[0]</c>).</summary>
    public string? this[int index] => Str.CharAt(Value, index);
}
