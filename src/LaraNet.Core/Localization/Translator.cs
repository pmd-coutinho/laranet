using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace LaraNet.Core.Localization;

/// <summary>
/// Called when a key is missing from every locale searched (Laravel's <c>handleMissingKeysUsing</c>). Return the
/// text to use instead of the key, or null to use the key. Lookups made inside the handler do not call it again.
/// </summary>
public delegate string? MissingTranslationKeyHandler(string key, IReadOnlyList<(string Name, object? Value)> replace, string locale, bool fallback);

/// <summary>
/// Laravel's translator (<c>Illuminate\Translation\Translator</c>, 12.x): lines from <c>lang/{locale}.json</c> and
/// <c>lang/{locale}/{group}.json</c>, a fallback locale, <c>:name</c> placeholders and pluralization. Register it
/// with <c>services.AddTranslator(...)</c>.
/// </summary>
/// <remarks>
/// <para>
/// One translator serves every request. It holds no per-request state: <see cref="Locale"/> is the application's
/// default locale (Laravel's <c>app.locale</c>), and the locale of a request lives on the request
/// (<c>request.SetLocale("pt")</c>, <c>request.Lang()</c>). Everything a request reads is built at startup and never
/// changes, so concurrent requests in different locales cannot affect each other.
/// </para>
/// <para>
/// <see cref="Get(string, ReadOnlySpan{ValueTuple{string, object}}, string?, bool)"/> follows Laravel's <c>get</c>:
/// the JSON line for the key, else the group line in the locale and then the fallback locale, else the key itself
/// (after the missing-key handler). Replacements are applied in one pass, longest name first, and replaced text is
/// never searched again, as PHP's <c>strtr</c> does.
/// </para>
/// </remarks>
public sealed class Translator
{
    private readonly MissingTranslationKeyHandler? _missingKeyHandler;
    private readonly Func<IReadOnlyList<string>, IEnumerable<string>>? _determineLocales;
    private readonly Dictionary<Type, Func<object, string>> _stringable;
    private readonly bool _useDefaultSelector;

    // The choice cache holds only keys the catalog has in the requested locale, so its size is bounded by the
    // (immutable) catalog, never by what callers pass. The colon cache is keyed by line text, which for a missing key
    // is the key a caller passed (__($input)): it skips long lines and starts over when full, so it stays bounded
    // and a burst of unknown lines cannot turn it off for good.
    private const int MaxCacheEntries = 4096;
    private const int MaxCachedLineLength = 512;
    private readonly ConcurrentDictionary<(string Locale, string Key), ChoiceCacheEntry> _choiceCache = new();
    private readonly ConcurrentDictionary<string, int[]> _colonCache = new(StringComparer.Ordinal);

    private sealed record ChoiceCacheEntry(string ResolvedLocale, MessageSelector.ParsedPluralLine Parsed);

    [InlineArray(8)]
    private struct PlaceholderBuffer
    {
        private Placeholder _element0;
    }

    // Laravel turns its handler off while the handler runs (an instance flag). Lookups are synchronous, so a
    // thread-static flag scopes that to the call without sharing it between requests.
    [ThreadStatic]
    private static bool t_inMissingKeyHandler;

    /// <summary>Creates a translator over <paramref name="catalog"/>.</summary>
    public Translator(TranslationCatalog catalog, string locale = "en", string? fallback = null)
        : this(catalog, locale, fallback, null, null, null, null)
    {
    }

    internal Translator(
        TranslationCatalog catalog,
        string locale,
        string? fallback,
        MissingTranslationKeyHandler? missingKeyHandler,
        Func<IReadOnlyList<string>, IEnumerable<string>>? determineLocales,
        Dictionary<Type, Func<object, string>>? stringable,
        MessageSelector? selector)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ValidateLocale(locale);
        if (fallback is not null)
            ValidateLocale(fallback);
        Catalog = catalog;
        Locale = locale;
        Fallback = string.IsNullOrEmpty(fallback) ? null : fallback;
        _missingKeyHandler = missingKeyHandler;
        _determineLocales = determineLocales;
        _stringable = stringable ?? [];
        Selector = selector ?? MessageSelector.Default;
        _useDefaultSelector = Selector.GetType() == typeof(MessageSelector);
    }

    /// <summary>Clears cached parsed plural forms, placeholder templates and validation lines.</summary>
    internal void ClearCaches()
    {
        _choiceCache.Clear();
        _colonCache.Clear();
        _localeCaches.Clear();
        Selector.ClearCache();
    }

    // P4: per-locale data derived from the (immutable) catalog, such as M15's flattened validation.custom and
    // validation.attributes lines. Only locales the catalog has are kept, so the cache is bounded by the catalog and
    // never by what requests send; with a custom locale resolver (determineLocalesUsing) nothing is kept.
    private readonly ConcurrentDictionary<(string Locale, Type Kind), object> _localeCaches = new();

    /// <summary>
    /// The value <paramref name="build"/> derives from this translator's lines in <paramref name="locale"/>, built
    /// once per locale (and again after <see cref="ClearCaches"/>).
    /// </summary>
    internal T LocaleCache<T>(string locale, Func<Translator, string, T> build) where T : class
    {
        if (_determineLocales is not null || !CatalogHasLocale(locale))
            return build(this, locale);
        if (_localeCaches.TryGetValue((locale, typeof(T)), out var cached))
            return (T)cached;
        var built = build(this, locale);
        return (T)_localeCaches.GetOrAdd((locale, typeof(T)), built);
    }

    private bool CatalogHasLocale(string locale)
    {
        var locales = Catalog.Locales;
        for (var i = 0; i < locales.Count; i++)
        {
            if (string.Equals(locales[i], locale, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>The lines.</summary>
    public TranslationCatalog Catalog { get; }

    /// <summary>The application's default locale (Laravel's <c>app.locale</c>), used when a request sets none.</summary>
    public string Locale { get; }

    /// <summary>The fallback locale (Laravel's <c>app.fallback_locale</c>), or null.</summary>
    public string? Fallback { get; }

    /// <summary>The plural selector.</summary>
    public MessageSelector Selector { get; }

    /// <summary>The locales that have lines.</summary>
    public IReadOnlyList<string> Locales => Catalog.Locales;

    /// <summary>
    /// Throws when <paramref name="locale"/> contains <c>/</c>, <c>\</c>, <c>..</c> or a NUL character, as Laravel's
    /// <c>setLocale</c> does, because a locale names files.
    /// </summary>
    public static void ValidateLocale(string locale)
    {
        ArgumentNullException.ThrowIfNull(locale);
        if (locale.Contains('/') || locale.Contains('\\') || locale.Contains("..", StringComparison.Ordinal) || locale.Contains('\0'))
            throw new ArgumentException("Invalid characters present in locale.", nameof(locale));
    }

    /// <summary>The translation of <paramref name="key"/> in the default locale, with replacements.</summary>
    public string Get(string key, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Get(key, replace, null, true);

    /// <summary>
    /// The translation of <paramref name="key"/> in <paramref name="locale"/> (or the default locale), searching the
    /// fallback locale when <paramref name="fallback"/> is true. A key that is missing returns the key, replaced.
    /// A key that names a group of lines rather than one line also returns the key; read it with <see cref="GetGroup"/>.
    /// </summary>
    public string Get(string key, ReadOnlySpan<(string Name, object? Value)> replace, string? locale, bool fallback = true)
        => Lookup(key, replace, string.IsNullOrEmpty(locale) ? Locale : locale, fallback, handleMissing: true, out _);

    private string Lookup(string key, ReadOnlySpan<(string Name, object? Value)> replace, string locale, bool fallback, bool handleMissing, out LookupResult found, bool raw = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Catalog.TryGetJson(locale, key, out var json))
        {
            // PHP: $line ?: $key. "" and "0" are falsy; the key is then not a line from the files.
            found = json is "" or "0" ? LookupResult.Missing : LookupResult.Line;
            return Apply(json is "" or "0" ? key : json, replace, raw);
        }

        if (fallback && _determineLocales is null)
        {
            if (Catalog.TryGetGroupValue(locale, key, out var value) && value is string line)
                return Found(line, replace, out found, raw);
            var groupFound = IsGroup(value);
            if (Fallback is { } fb && !string.Equals(fb, locale, StringComparison.Ordinal) &&
                Catalog.TryGetGroupValue(fb, key, out var fbValue))
            {
                if (fbValue is string fbLine)
                    return Found(fbLine, replace, out found, raw);
                groupFound |= IsGroup(fbValue);
            }
            if (groupFound)
            {
                found = LookupResult.Group;
                return Apply(key, replace, raw);
            }
        }
        else
        {
            var groupFound = false;
            foreach (var candidate in fallback ? LocaleArray(locale) : [locale])
            {
                if (!Catalog.TryGetGroupValue(candidate, key, out var value))
                    continue;
                if (value is string line)
                    return Found(line, replace, out found, raw);
                groupFound |= IsGroup(value);
            }
            if (groupFound)
            {
                found = LookupResult.Group;
                return Apply(key, replace, raw);
            }
        }

        found = LookupResult.Missing;
        if (handleMissing && _missingKeyHandler is not null && !t_inMissingKeyHandler)
        {
            t_inMissingKeyHandler = true;
            try
            {
                key = _missingKeyHandler(key, replace.ToArray(), locale, fallback) ?? key;
            }
            finally
            {
                t_inMissingKeyHandler = false;
            }
        }
        return Apply(key, replace, raw);
    }

    // getLine returns a group only "if (is_array($line) && count($line) > 0)": an empty group is a missing key.
    private static bool IsGroup(object? value) => value is IReadOnlyDictionary<string, object> { Count: > 0 };

    private enum LookupResult
    {
        Missing,
        Line,
        Group,
    }

    private string Found(string line, ReadOnlySpan<(string Name, object? Value)> replace, out LookupResult found, bool raw)
    {
        found = LookupResult.Line;
        return Apply(line, replace, raw);
    }

    // raw: the line without replacements, for a caller that applies them itself (GetHtmlAndText).
    private string Apply(string line, ReadOnlySpan<(string Name, object? Value)> replace, bool raw)
        => raw ? line : replace.IsEmpty ? line : Replace(line, replace, _stringable, null, colons: GetColonPositions(line));

    /// <summary>
    /// The translation as HTML (<c>__html</c> in a view): the line's own markup is kept, each replacement value is
    /// HTML-encoded after its <c>:Name</c>/<c>:NAME</c> form is made. A missing key is encoded whole, since it is not
    /// a line from the application's files.
    /// </summary>
    public string GetHtml(string key, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
        => GetHtmlAndText(key, replace, locale).Html;

    /// <summary>
    /// One lookup (so the missing-key handler runs once, as for <c>get</c>), and from its line both the HTML and the
    /// plain text. A <see cref="Views.TranslatedHtml"/> replacement value is already HTML: it is not encoded again.
    /// </summary>
    internal (string Html, string Text) GetHtmlAndText(string key, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
    {
        locale = string.IsNullOrEmpty(locale) ? Locale : locale;
        var line = Lookup(key, replace, locale, true, handleMissing: true, out var found, raw: true);
        var text = Replace(line, replace, _stringable, null);
        return (found == LookupResult.Line ? Replace(line, replace, _stringable, null, htmlEncodeValues: true) : Views.HtmlWriter.Encode(text), text);
    }

    /// <summary>
    /// The lines of a group or nested array (<c>validation.between</c>, <c>validation.custom</c>), without
    /// replacements, from <paramref name="locale"/> or the fallback locale; null when there is none. Laravel's
    /// <c>get</c> returns these as arrays.
    /// </summary>
    public IReadOnlyDictionary<string, object>? GetGroup(string key, string? locale = null, bool fallback = true)
    {
        foreach (var candidate in fallback ? LocaleArray(string.IsNullOrEmpty(locale) ? Locale : locale) : [string.IsNullOrEmpty(locale) ? Locale : locale])
        {
            if (Catalog.TryGetGroupValue(candidate, key, out var value) && IsGroup(value))
                return (IReadOnlyDictionary<string, object>)value;
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="key"/> has a line in <paramref name="locale"/> (or, with <paramref name="fallback"/>,
    /// the fallback locale). Laravel's <c>has</c>: the missing-key handler is not called, and a group line whose text
    /// is the key itself counts as missing.
    /// </summary>
    public bool Has(string key, string? locale = null, bool fallback = true)
    {
        locale = string.IsNullOrEmpty(locale) ? Locale : locale;
        var line = Lookup(key, default, locale, fallback, handleMissing: false, out var found);
        if (Catalog.TryGetJson(locale, key, out _))
            return true;
        // A group (Laravel returns an array) is never the key; a line is missing when its text is the key.
        return found == LookupResult.Group || !string.Equals(line, key, StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="key"/> has a line in <paramref name="locale"/> itself (Laravel's <c>hasForLocale</c>).</summary>
    public bool HasForLocale(string key, string? locale = null) => Has(key, locale, fallback: false);

    /// <summary>
    /// The pluralized translation of <paramref name="key"/> for <paramref name="number"/> (Laravel's <c>choice</c>):
    /// <c>:count</c> is replaced by the number unless a replacement named <c>count</c> is given.
    /// </summary>
    public string Choice(string key, long number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => ChoiceCore(key, number, countIsLong: true, longNumber: number, replace, null);

    /// <inheritdoc cref="Choice(string, long, ReadOnlySpan{ValueTuple{string, object}})"/>
    public string Choice(string key, double number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => ChoiceCore(key, number, countIsLong: false, longNumber: 0, replace, null);

    /// <summary>The pluralized translation for the number of items in <paramref name="items"/>.</summary>
    public string Choice(string key, ICollection items, params ReadOnlySpan<(string Name, object? Value)> replace)
    {
        ArgumentNullException.ThrowIfNull(items);
        return Choice(key, (long)items.Count, replace);
    }

    /// <summary>The pluralized translation in <paramref name="locale"/>.</summary>
    public string Choice(string key, double number, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
        => ChoiceCore(key, number, countIsLong: false, longNumber: 0, replace, locale);

    /// <summary>The pluralized translation in <paramref name="locale"/>.</summary>
    public string Choice(string key, long number, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
        => ChoiceCore(key, number, countIsLong: true, longNumber: number, replace, locale);

    private string ChoiceCore(string key, double number, bool countIsLong, long longNumber, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
    {
        locale = string.IsNullOrEmpty(locale) ? Locale : locale;
        string chosen;
        if (_useDefaultSelector && _missingKeyHandler is null && _determineLocales is null)
        {
            var entry = GetOrCacheChoice(locale, key);
            chosen = Selector.ChooseParsed(entry.Parsed, number, entry.ResolvedLocale);
        }
        else
        {
            // localeForChoice: the requested locale when it has the key itself, else the fallback.
            var resolvedLocale = HasForLocale(key, locale) ? locale : Fallback ?? locale;
            var line = Get(key, default, resolvedLocale);
            chosen = Selector.Choose(line, number, resolvedLocale);
        }

        // Fast path: common plural case with no extra replacements and a long count -> format count on stack!
        if (replace.IsEmpty)
        {
            if (chosen.Length == 0)
                return chosen;
            var colons = GetColonPositions(chosen);
            if (colons.Length == 0)
                return chosen;
            if (countIsLong)
            {
                Span<char> countBuf = stackalloc char[24];
                longNumber.TryFormat(countBuf, out var len, provider: CultureInfo.InvariantCulture);
                return ReplaceCountOnly(chosen, colons, countBuf[..len]);
            }
            return ReplaceCountOnly(chosen, colons, MessageSelector.PhpNumberText(number).AsSpan());
        }

        // if (! isset($replace['count'])) $replace['count'] = $number; isset is false for a null value.
        foreach (var (name, value) in replace)
        {
            if (name == "count" && value is not null)
                return Replace(chosen, replace, _stringable, null, colons: GetColonPositions(chosen));
        }
        var countText = countIsLong ? longNumber.ToString(CultureInfo.InvariantCulture) : MessageSelector.PhpNumberText(number);
        return Replace(chosen, replace, _stringable, countText, colons: GetColonPositions(chosen));
    }

    private ChoiceCacheEntry GetOrCacheChoice(string locale, string key)
    {
        var cacheKey = (locale, key);
        if (_choiceCache.TryGetValue(cacheKey, out var cached))
            return cached;
        var inLocale = HasForLocale(key, locale);
        var resolvedLocale = inLocale ? locale : Fallback ?? locale;
        var line = Get(key, default, resolvedLocale);
        var entry = new ChoiceCacheEntry(resolvedLocale, Selector.GetParsed(line));
        // Only a catalog key in a catalog locale: a missing key or an unknown locale (both can come from a request)
        // is resolved again on the next call.
        if (inLocale)
            _choiceCache.TryAdd(cacheKey, entry);
        return entry;
    }

    private int[] GetColonPositions(string line)
    {
        if (_colonCache.TryGetValue(line, out var cached))
            return cached;
        var count = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == ':')
                count++;
        }
        var positions = count == 0 ? Array.Empty<int>() : new int[count];
        if (count > 0)
        {
            var idx = 0;
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] == ':')
                    positions[idx++] = i;
            }
        }
        if (line.Length <= MaxCachedLineLength)
        {
            if (_colonCache.Count >= MaxCacheEntries)
                _colonCache.Clear();
            _colonCache.TryAdd(line, positions);
        }
        return positions;
    }

    private static string ReplaceCountOnly(string line, int[] colons, ReadOnlySpan<char> countSpan)
    {
        DefaultInterpolatedStringHandler builder = default;
        var replaced = false;
        var copied = 0;
        for (var c = 0; c < colons.Length; c++)
        {
            var i = colons[c];
            if (i < copied || i + 6 > line.Length)
                continue;
            // Match ":count", ":Count", or ":COUNT"
            if (!MatchesCount(line, i + 1))
                continue;
            if (!replaced)
            {
                builder = new DefaultInterpolatedStringHandler(line.Length + countSpan.Length, 0);
                replaced = true;
            }
            builder.AppendFormatted(line.AsSpan(copied, i - copied));
            builder.AppendFormatted(countSpan);
            copied = i + 6;
        }
        if (!replaced)
            return line;
        builder.AppendFormatted(line.AsSpan(copied));
        return builder.ToStringAndClear();
    }

    private static bool MatchesCount(string line, int at)
    {
        var c0 = line[at];
        if (c0 == 'c')
            return line[at + 1] == 'o' && line[at + 2] == 'u' && line[at + 3] == 'n' && line[at + 4] == 't';
        if (c0 == 'C')
        {
            if (line[at + 1] == 'o')
                return line[at + 2] == 'u' && line[at + 3] == 'n' && line[at + 4] == 't';
            return line[at + 1] == 'O' && line[at + 2] == 'U' && line[at + 3] == 'N' && line[at + 4] == 'T';
        }
        return false;
    }

    internal void WriteGetTo(ref Views.HtmlWriter writer, string key, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
    {
        locale = string.IsNullOrEmpty(locale) ? Locale : locale;
        var line = Lookup(key, replace, locale, true, handleMissing: true, out _, raw: true);
        WriteReplacedTo(ref writer, line, replace, null);
    }

    internal void WriteChoiceTo(ref Views.HtmlWriter writer, string key, long number, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
    {
        locale = string.IsNullOrEmpty(locale) ? Locale : locale;
        string chosen;
        if (_useDefaultSelector && _missingKeyHandler is null && _determineLocales is null)
        {
            var entry = GetOrCacheChoice(locale, key);
            chosen = Selector.ChooseParsed(entry.Parsed, number, entry.ResolvedLocale);
        }
        else
        {
            var resolvedLocale = HasForLocale(key, locale) ? locale : Fallback ?? locale;
            var line = Get(key, default, resolvedLocale);
            chosen = Selector.Choose(line, number, resolvedLocale);
        }

        if (replace.IsEmpty)
        {
            var colons = GetColonPositions(chosen);
            if (colons.Length == 0)
            {
                writer.Write(chosen);
                return;
            }
            Span<char> countBuf = stackalloc char[24];
            number.TryFormat(countBuf, out var len, provider: CultureInfo.InvariantCulture);
            var countSpan = countBuf[..len];
            var copied = 0;
            for (var c = 0; c < colons.Length; c++)
            {
                var i = colons[c];
                if (i < copied || i + 6 > chosen.Length || !MatchesCount(chosen, i + 1))
                    continue;
                writer.Write(chosen.AsSpan(copied, i - copied));
                writer.Write(countSpan);
                copied = i + 6;
            }
            writer.Write(chosen.AsSpan(copied));
            return;
        }

        foreach (var (name, value) in replace)
        {
            if (name == "count" && value is not null)
            {
                WriteReplacedTo(ref writer, chosen, replace, null);
                return;
            }
        }
        WriteReplacedTo(ref writer, chosen, replace, number.ToString(CultureInfo.InvariantCulture));
    }

    internal void WriteChoiceTo(ref Views.HtmlWriter writer, string key, double number, ReadOnlySpan<(string Name, object? Value)> replace, string? locale)
        => writer.Write(Choice(key, number, replace, locale));

    private void WriteReplacedTo(ref Views.HtmlWriter writer, string line, ReadOnlySpan<(string Name, object? Value)> replace, string? countText)
    {
        if ((replace.IsEmpty && countText is null) || line.Length == 0)
        {
            writer.Write(line);
            return;
        }

        var needed = replace.Length + (countText is not null ? 1 : 0);
        if (needed <= 8)
        {
            PlaceholderBuffer stackBuf = default;
            WriteReplacedCore(ref writer, line, replace, countText, stackBuf);
            return;
        }

        var rented = System.Buffers.ArrayPool<Placeholder>.Shared.Rent(needed);
        try
        {
            WriteReplacedCore(ref writer, line, replace, countText, rented);
        }
        finally
        {
            System.Buffers.ArrayPool<Placeholder>.Shared.Return(rented, clearArray: true);
        }
    }

    private void WriteReplacedCore(ref Views.HtmlWriter writer, string line, ReadOnlySpan<(string Name, object? Value)> replace, string? countText, Span<Placeholder> buffer)
    {
        var count = 0;
        var tagsModified = false;
        foreach (var (name, value) in replace)
        {
            if (value is Func<string, string> tag)
            {
                line = ReplaceTags(line, name, tag);
                tagsModified = true;
                continue;
            }
            if (name.Length == 0)
                continue;
            buffer[count++] = value is Views.TranslatedHtml nested
                ? new Placeholder(name, nested.Text)
                : new Placeholder(name, ValueText(value, _stringable));
        }
        if (countText is not null)
            buffer[count++] = new Placeholder("count", countText);
        if (count == 0)
        {
            writer.Write(line);
            return;
        }
        var colons = tagsModified ? null : GetColonPositions(line);
        if (colons is { Length: 0 })
        {
            writer.Write(line);
            return;
        }
        WriteStrtrTo(ref writer, line, buffer[..count], colons);
    }

    private static void WriteStrtrTo(ref Views.HtmlWriter writer, string line, Span<Placeholder> pairs, int[]? colons)
    {
        var copied = 0;
        if (colons is not null)
        {
            for (var c = 0; c < colons.Length; c++)
            {
                var i = colons[c];
                if (i < copied)
                    continue;
                if (!FindBestMatch(line, i, pairs, out var best, out var bestForm, out var bestLength))
                    continue;
                writer.Write(line.AsSpan(copied, i - copied));
                writer.Write(pairs[best].Value(bestForm));
                copied = i + bestLength + 1;
            }
            writer.Write(line.AsSpan(copied));
            return;
        }

        var colon = line.IndexOf(':');
        if (colon < 0)
        {
            writer.Write(line);
            return;
        }
        for (var i = colon; i < line.Length; i++)
        {
            if (line[i] != ':')
                continue;
            if (!FindBestMatch(line, i, pairs, out var best, out var bestForm, out var bestLength))
                continue;
            writer.Write(line.AsSpan(copied, i - copied));
            writer.Write(pairs[best].Value(bestForm));
            i += bestLength;
            copied = i + 1;
        }
        writer.Write(line.AsSpan(copied));
    }

    private IEnumerable<string> LocaleArray(string locale)
    {
        // array_values(array_unique(array_filter([$locale, $this->fallback]))), then determineLocalesUsing.
        IReadOnlyList<string> locales = Fallback is null || Fallback == locale ? [locale] : [locale, Fallback];
        if (_determineLocales is null)
            return locales;
        return _determineLocales(locales).Where(static l => !string.IsNullOrEmpty(l)).Distinct(StringComparer.Ordinal);
    }

    /// <summary>
    /// Applies <paramref name="replace"/> to <paramref name="line"/> as Laravel's <c>makeReplacements</c>: a
    /// <c>Func&lt;string, string&gt;</c> value rewrites each <c>&lt;name&gt;...&lt;/name&gt;</c>; any other value
    /// replaces <c>:name</c>, <c>:Name</c> (first letter upper-cased) and <c>:NAME</c> (upper-cased).
    /// </summary>
    public string MakeReplacements(string line, ReadOnlySpan<(string Name, object? Value)> replace)
        => Replace(line, replace, _stringable);

    internal static string Replace(string line, ReadOnlySpan<(string Name, object? Value)> replace, Dictionary<Type, Func<object, string>>? stringable)
        => Replace(line, replace, stringable, null);

    // countText, when given, is one more replacement named "count" after the others (trans_choice's :count).
    internal static string Replace(string line, ReadOnlySpan<(string Name, object? Value)> replace, Dictionary<Type, Func<object, string>>? stringable, string? countText, bool htmlEncodeValues = false, int[]? colons = null)
    {
        if ((replace.IsEmpty && countText is null) || line.Length == 0)
            return line;

        var needed = replace.Length + (countText is not null ? 1 : 0);
        if (needed <= 8)
        {
            PlaceholderBuffer stackBuf = default;
            return ReplaceCore(line, replace, stringable, countText, htmlEncodeValues, colons, stackBuf);
        }

        // Laravel builds $shouldReplace (":Name", ":NAME", ":name" for each entry, in order, a later entry for the same
        // search text winning) and then calls strtr. The search texts are not built here: each entry is matched in
        // place, in its three forms, so a line without a placeholder allocates nothing.
        var rented = System.Buffers.ArrayPool<Placeholder>.Shared.Rent(needed);
        try
        {
            return ReplaceCore(line, replace, stringable, countText, htmlEncodeValues, colons, rented);
        }
        finally
        {
            System.Buffers.ArrayPool<Placeholder>.Shared.Return(rented, clearArray: true);
        }
    }

    private static string ReplaceCore(string line, ReadOnlySpan<(string Name, object? Value)> replace, Dictionary<Type, Func<object, string>>? stringable, string? countText, bool htmlEncodeValues, int[]? colons, Span<Placeholder> buffer)
    {
        var count = 0;
        foreach (var (name, value) in replace)
        {
            if (value is Func<string, string> tag)
            {
                line = ReplaceTags(line, name, tag);
                colons = null;
                continue;
            }
            if (name.Length == 0)
                continue;
            // A nested __html result is HTML in an HTML line and its plain text in a text line.
            buffer[count++] = value is Views.TranslatedHtml nested
                ? new Placeholder(name, htmlEncodeValues ? nested.Html : nested.Text, trusted: htmlEncodeValues)
                : new Placeholder(name, ValueText(value, stringable));
        }
        if (countText is not null)
            buffer[count++] = new Placeholder("count", countText);
        return count == 0 ? line : Strtr(line, buffer[..count], htmlEncodeValues, colons);
    }

    // One replacement: its name and text, and the three forms of each, built only when matched.
    private struct Placeholder(string name, string text, bool trusted = false)
    {
        public readonly string Name = name;
        public readonly string Text = text;
        public readonly bool Trusted = trusted;
        private readonly bool _ascii = System.Text.Ascii.IsValid(name);
        private string? _ucName, _upperName, _ucText, _upperText;

        // Form 0 is ":Name", 1 ":NAME", 2 ":name", the order Laravel sets them in.
        public bool Matches(string line, int at, int form)
        {
            if (at + Name.Length > line.Length)
                return false;
            if (form == 2)
                return string.CompareOrdinal(line, at, Name, 0, Name.Length) == 0;
            if (!_ascii)
            {
                var search = form == 0 ? _ucName ??= UcFirst(Name) : _upperName ??= Name.ToUpperInvariant();
                return search.Length == Name.Length && string.CompareOrdinal(line, at, search, 0, search.Length) == 0;
            }
            if (line[at] != char.ToUpperInvariant(Name[0]))
                return false;
            for (var k = 1; k < Name.Length; k++)
            {
                var expected = form == 0 ? Name[k] : char.ToUpperInvariant(Name[k]);
                if (line[at + k] != expected)
                    return false;
            }
            return true;
        }

        public string Value(int form) => form switch
        {
            0 => _ucText ??= UcFirst(Text),
            1 => _upperText ??= Upper(Text),
            _ => Text,
        };
    }

    private static bool FindBestMatch(string line, int colonIndex, Span<Placeholder> pairs, out int best, out int bestForm, out int bestLength)
    {
        best = -1;
        bestForm = 0;
        bestLength = 0;
        for (var p = 0; p < pairs.Length; p++)
        {
            var length = pairs[p].Name.Length;
            if (length < bestLength)
                continue;
            for (var form = 0; form < 3; form++)
            {
                if (pairs[p].Matches(line, colonIndex + 1, form))
                {
                    best = p;
                    bestForm = form;
                    bestLength = length;
                }
            }
        }
        return best >= 0;
    }

    // PHP's strtr($line, $pairs): at each position the longest search text that matches is replaced, and replaced
    // text is never searched again. Every search text starts with ':'. Searches of equal length that match are the
    // same text, so the last one set wins, as in Laravel's array.
    private static string Strtr(string line, Span<Placeholder> pairs, bool htmlEncodeValues, int[]? colons = null)
    {
        if (colons is { Length: 0 })
            return line;
        DefaultInterpolatedStringHandler builder = default;
        var replaced = false;
        var copied = 0;
        if (colons is not null)
        {
            for (var c = 0; c < colons.Length; c++)
            {
                var i = colons[c];
                if (i < copied)
                    continue;
                if (!FindBestMatch(line, i, pairs, out var best, out var bestForm, out var bestLength))
                    continue;
                if (!replaced)
                {
                    builder = new DefaultInterpolatedStringHandler(line.Length, 0);
                    replaced = true;
                }
                builder.AppendFormatted(line.AsSpan(copied, i - copied));
                var value = pairs[best].Value(bestForm);
                builder.AppendFormatted(htmlEncodeValues && !pairs[best].Trusted ? Views.HtmlWriter.Encode(value) : value);
                copied = i + bestLength + 1;
            }
        }
        else
        {
            var colon = line.IndexOf(':');
            if (colon < 0)
                return line;
            for (var i = colon; i < line.Length; i++)
            {
                if (line[i] != ':')
                    continue;
                if (!FindBestMatch(line, i, pairs, out var best, out var bestForm, out var bestLength))
                    continue;
                if (!replaced)
                {
                    builder = new DefaultInterpolatedStringHandler(line.Length, 0);
                    replaced = true;
                }
                builder.AppendFormatted(line.AsSpan(copied, i - copied));
                var value = pairs[best].Value(bestForm);
                builder.AppendFormatted(htmlEncodeValues && !pairs[best].Trusted ? Views.HtmlWriter.Encode(value) : value);
                i += bestLength;
                copied = i + 1;
            }
        }
        if (!replaced)
            return line;
        builder.AppendFormatted(line.AsSpan(copied));
        return builder.ToStringAndClear();
    }

    // preg_replace_callback('/<name>(.*?)<\/name>/', ...): '.' does not match a newline, so a tag whose content
    // spans lines is left as it is.
    private static string ReplaceTags(string line, string name, Func<string, string> tag)
    {
        var open = "<" + name + ">";
        var close = "</" + name + ">";
        var start = line.IndexOf(open, StringComparison.Ordinal);
        if (start < 0)
            return line;
        var builder = new StringBuilder(line.Length);
        var copied = 0;
        while (start >= 0)
        {
            var contentStart = start + open.Length;
            var end = line.IndexOf(close, contentStart, StringComparison.Ordinal);
            if (end < 0)
                break;
            var newline = line.IndexOf('\n', contentStart, end - contentStart);
            if (newline >= 0)
            {
                start = line.IndexOf(open, start + 1, StringComparison.Ordinal);
                continue;
            }
            builder.Append(line, copied, start - copied).Append(tag(line.Substring(contentStart, end - contentStart)));
            copied = end + close.Length;
            start = line.IndexOf(open, copied, StringComparison.Ordinal);
        }
        return builder.Append(line, copied, line.Length - copied).ToString();
    }

    /// <summary>
    /// The text of a replacement value: null is empty, a registered stringable handler wins, an enum is its name (a
    /// C# enum has no backing string), a number or date uses the invariant culture, a bool is <c>true</c> or <c>false</c>.
    /// </summary>
    internal static string ValueText(object? value, Dictionary<Type, Func<object, string>>? stringable)
    {
        switch (value)
        {
            case null:
                return string.Empty;
            case string text:
                return text;
            case bool flag:
                return flag ? "true" : "false";
            case double d:
                return MessageSelector.PhpNumberText(d);
            case float f:
                return MessageSelector.PhpNumberText(f);
        }
        if (stringable is { Count: > 0 } && stringable.TryGetValue(value.GetType(), out var handler))
            return handler(value);
        return value switch
        {
            Enum e => e.ToString(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
    }

    // mb_strtoupper: .NET's simple mapping, plus the full mapping of "ß" to "SS" that PHP applies.
    private static string Upper(string value)
    {
        var upper = value.ToUpperInvariant();
        return upper.Contains('ß') ? upper.Replace("ß", "SS", StringComparison.Ordinal) : upper;
    }

    // Str::ucfirst: the first character upper-cased (multibyte-aware), the rest unchanged.
    private static string UcFirst(string value)
    {
        if (value.Length == 0)
            return value;
        if (char.IsHighSurrogate(value[0]) && value.Length > 1)
        {
            var upper = char.ConvertFromUtf32(char.ConvertToUtf32(value[0], value[1])).ToUpperInvariant();
            return upper + value[2..];
        }
        // mb_strtoupper's full case mapping: "ß" is "SS".
        if (value[0] == 'ß')
            return "SS" + value[1..];
        var first = char.ToUpperInvariant(value[0]);
        return first == value[0] ? value : first + value[1..];
    }

    /// <summary>
    /// Laravel's <c>parseKey</c>: (namespace, group, item). The namespace is <c>*</c> without <c>::</c>; the item is
    /// null for a key without a dot.
    /// </summary>
    public static (string Namespace, string Group, string? Item) ParseKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var ns = "*";
        var rest = key;
        var colons = key.IndexOf("::", StringComparison.Ordinal);
        if (colons >= 0)
        {
            ns = key[..colons];
            rest = key[(colons + 2)..];
            // PHP's [$namespace, $item] = explode('::', $key) drops anything after a second '::'.
            var second = rest.IndexOf("::", StringComparison.Ordinal);
            if (second >= 0)
                rest = rest[..second];
        }
        var dot = rest.IndexOf('.');
        return dot < 0 ? (ns, rest, null) : (ns, rest[..dot], rest[(dot + 1)..]);
    }
}
