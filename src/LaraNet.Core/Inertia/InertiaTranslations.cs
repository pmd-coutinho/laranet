using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;

namespace LaraNet.Core.Inertia;

/// <summary>
/// M14: the lines an Inertia page reads with <c>laravel-vue-i18n</c>'s <c>trans</c> and <c>transChoice</c>, in the
/// request's locale. <see cref="Lines"/> are the locale's own lines and <see cref="Fallback"/> the fallback locale's
/// lines for the keys the locale lacks, both as flat maps of <c>group.key</c> to line, the form the package reads.
/// The client merges them; it uses <see cref="FallbackLocale"/>'s plural rule for a key from <see cref="Fallback"/>,
/// as the server's <c>Choice</c> does.
/// </summary>
/// <remarks>
/// Only the groups named in <see cref="ShareTranslationsAttribute"/> are sent, and only for the current locale. The
/// prop is a once prop remembered under <c>laranet.translations.{locale}.{version}</c>: the client keeps it across
/// visits, the server skips it while the client has it, and a locale switch sends the new locale's lines once.
/// <see cref="Version"/> is a hash of the lines, so a deploy that changes only line files gives a new key: an open
/// tab gets the new lines with its next visit, and the client and the SSR server replace the lines they hold.
/// </remarks>
public sealed record InertiaTranslations(
    string Locale,
    string FallbackLocale,
    IReadOnlyDictionary<string, string> Lines,
    IReadOnlyDictionary<string, string> Fallback)
{
    // One set of lines per catalog, locale and groups: the catalog is immutable, so the lines never change.
    private static readonly ConditionalWeakTable<TranslationCatalog, ConcurrentDictionary<string, InertiaTranslations>> Cache = new();

    private string? _version;

    /// <summary>
    /// A hash of the locale, the fallback locale and every line (16 hex digits of SHA-256): the content version, which
    /// changes when any shared line does and only then.
    /// </summary>
    public string Version => _version ??= ComputeVersion();

    /// <summary>
    /// The prop for <paramref name="request"/>'s locale: a once prop with the key
    /// <c>laranet.translations.{locale}.{version}</c>, sent only when the client does not have those lines yet. The
    /// lines are built once per catalog, locale and groups, so naming the version costs a dictionary lookup.
    /// </summary>
    public static InertiaProp<InertiaTranslations> Share(Request request, IReadOnlyList<string> groups)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(groups);
        var lang = request.Lang();
        var locale = lang.Locale;
        var translator = lang.Translator ?? FrameworkLines.Default;
        var translations = For(translator, locale, groups);
        return Inertia.Once(() => translations).As("laranet.translations." + locale + "." + translations.Version);
    }

    /// <summary>
    /// A JSON answer with the lines of <paramref name="locale"/>, for <c>loadLanguageAsync</c> of a locale no page has
    /// shared yet; 404 for a locale a request may not switch to. That is <see cref="SetLocale.SupportedLocales"/>
    /// (<see cref="TranslatorOptions.SupportedLocales"/>, by default the locales that have lines), so the endpoint
    /// offers the locales the application offers. The lines are the application's own text, the same for every user.
    /// </summary>
    public static Response Respond(Request request, string locale, IReadOnlyList<string> groups)
    {
        ArgumentNullException.ThrowIfNull(request);
        var translator = request.Lang().Translator ?? FrameworkLines.Default;
        var supported = request.Services?.GetService<SetLocale>()?.SupportedLocales ?? translator.Locales;
        if (string.IsNullOrEmpty(locale) || !supported.Contains(locale, StringComparer.Ordinal))
            return Response.NotFound();
        // The props' JSON options (web defaults: camelCase), so the answer has the shape of the shared prop.
        var json = request.Services?.GetService<InertiaOptions>()?.JsonOptions ?? new InertiaOptions().JsonOptions;
        return Response.Json(For(translator, locale, groups), (JsonTypeInfo<InertiaTranslations>)json.GetTypeInfo(typeof(InertiaTranslations)));
    }

    /// <summary>The lines of <paramref name="groups"/> in <paramref name="locale"/>, with the fallback locale's for the keys it lacks.</summary>
    public static InertiaTranslations For(Translator translator, string locale, IReadOnlyList<string> groups)
    {
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(groups);
        var fallbackLocale = translator.Fallback ?? locale;
        var cacheKey = locale + "\n" + string.Join("\n", groups);
        return Cache.GetOrCreateValue(translator.Catalog).GetOrAdd(cacheKey, _ => Build(translator.Catalog, locale, fallbackLocale, groups));
    }

    private static InertiaTranslations Build(TranslationCatalog catalog, string locale, string fallbackLocale, IReadOnlyList<string> groups)
    {
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var fallback = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var (key, line) in catalog.GroupLines(locale, group + "."))
                lines[key] = line;
            if (fallbackLocale == locale)
                continue;
            foreach (var (key, line) in catalog.GroupLines(fallbackLocale, group + "."))
            {
                // The server's get: a key that is a group in the locale is not looked up in the fallback as a line.
                if (!catalog.TryGetGroupValue(locale, key, out _))
                    fallback[key] = line;
            }
        }
        return new InertiaTranslations(locale, fallbackLocale, new Dictionary<string, string>(lines, StringComparer.Ordinal),
            new Dictionary<string, string>(fallback, StringComparer.Ordinal));
    }

    private string ComputeVersion()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string text)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(text));
            hash.AppendData([0]);
        }
        Add(Locale);
        Add(FallbackLocale);
        foreach (var (name, map) in new[] { ("lines", Lines), ("fallback", Fallback) })
        {
            Add(name);
            foreach (var key in map.Keys.Order(StringComparer.Ordinal))
            {
                Add(key);
                Add(map[key]);
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }
}

/// <summary>
/// Marks the shared prop that carries <see cref="InertiaTranslations"/>, with the groups it sends:
/// <c>[ShareTranslations("messages")] public required InertiaProp&lt;InertiaTranslations&gt; Translations { get; init; }</c>.
/// The generator adds a static <c>TranslationGroups</c> to the shared props class (pass it to
/// <see cref="InertiaTranslations.Share"/>) and writes a TypeScript <c>TranslationKey</c> union of the fallback
/// locale's keys in those groups, so a page that looks up a key with no line fails <c>vue-tsc</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ShareTranslationsAttribute(params string[] groups) : Attribute
{
    public IReadOnlyList<string> Groups { get; } = groups;
}
