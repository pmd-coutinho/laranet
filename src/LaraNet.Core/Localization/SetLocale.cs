// Accept-Language negotiation ported from Symfony HttpFoundation (symfony/http-foundation), MIT License,
// Copyright (c) 2004-present Fabien Potencier: Request::getPreferredLanguage and AcceptHeader.
// See THIRD-PARTY-NOTICES.md.
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Web;

namespace LaraNet.Core.Localization;

/// <summary>
/// A user with a preferred locale (Laravel's <c>HasLocalePreference</c> contract). <see cref="SetLocale"/> uses it
/// for a signed-in user when the session has no locale.
/// </summary>
public interface IHasLocalePreference
{
    /// <summary>The user's locale, or null for none.</summary>
    string? PreferredLocale();
}

/// <summary>
/// Sets each request's locale, in order, from:
/// <list type="number">
/// <item>the session value <see cref="TranslatorOptions.SessionKey"/> (<c>locale</c>), on a web route;</item>
/// <item>the signed-in user, when it implements <see cref="IHasLocalePreference"/>;</item>
/// <item>the <c>Accept-Language</c> header, negotiated as Symfony's <c>Request::getPreferredLanguage</c> does;</item>
/// <item>otherwise the translator's default locale.</item>
/// </list>
/// Only <see cref="TranslatorOptions.SupportedLocales"/> (by default, the locales that have lines) are accepted, so a
/// session value or header cannot select a locale the application does not have.
/// </summary>
/// <remarks>
/// Laravel has no such middleware built in; applications write this one. Add it to a group after the web group's
/// session and authentication, for example <c>router.Web().Middleware&lt;SetLocale&gt;().Group(...)</c>. It is a
/// singleton with no state: the locale is stored on the request.
/// </remarks>
public sealed partial class SetLocale(Translator translator, TranslatorOptions options) : IMiddleware
{
    private readonly string[] _supported = options.SupportedLocales.Count > 0
        ? [.. options.SupportedLocales]
        : [.. translator.Locales];

    /// <summary>The locales accepted from a request.</summary>
    public IReadOnlyList<string> SupportedLocales => _supported;

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        request.SetItem(RequestLocalization.LocaleItem, Resolve(request));
        return next(request);
    }

    /// <summary>The locale <see cref="HandleAsync"/> sets for <paramref name="request"/>.</summary>
    public string Resolve(Request request)
    {
        if (request.IsWeb() && request.WebState!.Session is { } session && Supported(session.Get(options.SessionKey)) is { } fromSession)
            return fromSession;
        if (request.GetItem<object>(AuthRequestExtensions.UserItemKey) is IHasLocalePreference user && Supported(user.PreferredLocale()) is { } fromUser)
            return fromUser;
        if (request.Header("Accept-Language") is { Length: > 0 } header && PreferredLanguage(header, _supported) is { } fromHeader)
            return fromHeader;
        return translator.Locale;
    }

    private string? Supported(string? locale)
    {
        if (string.IsNullOrEmpty(locale))
            return null;
        foreach (var supported in _supported)
        {
            if (string.Equals(supported, locale, StringComparison.Ordinal))
                return supported;
        }
        return null;
    }

    /// <summary>
    /// Symfony's <c>getPreferredLanguage($locales)</c> without its last step: the header's languages by quality, in
    /// Symfony's form (<c>PT-br</c> is <c>pt_BR</c>, <c>zh-hant-tw</c> is <c>zh_Hant_TW</c>), each tried as its
    /// combinations (<c>zh_Hant_TW</c>, <c>zh_Hant</c>, <c>zh_TW</c>, <c>zh</c>) against the supported locales in the
    /// same form; a supported locale matches a combination it equals or starts with followed by <c>_</c>. The
    /// supported locale is returned as the application wrote it. Symfony then returns the first supported locale
    /// when none matches; this returns null, so the application's default locale applies instead.
    /// </summary>
    public static string? PreferredLanguage(string acceptLanguage, IReadOnlyList<string> supported)
    {
        if (supported.Count == 0)
            return null;
        var formatted = new string[supported.Count];
        for (var i = 0; i < formatted.Length; i++)
            formatted[i] = FormatLocale(supported[i]);
        foreach (var language in Languages(acceptLanguage))
        {
            foreach (var combination in Combinations(language))
            {
                for (var i = 0; i < formatted.Length; i++)
                {
                    var locale = formatted[i];
                    if (locale == combination ||
                        (locale.Length > combination.Length && locale[combination.Length] == '_' && locale.StartsWith(combination, StringComparison.Ordinal)))
                        return supported[i];
                }
            }
        }
        return null;
    }

    // getLanguageCombinations: array_unique([language_Script_REGION, language_Script, language_REGION, language]).
    private static IEnumerable<string> Combinations(string locale)
    {
        var (language, script, region) = Components(locale);
        var seen = new List<string>(4);
        foreach (var combination in new[] { Join(language, script, region), Join(language, script, null), Join(language, null, region), language })
        {
            if (!seen.Contains(combination))
            {
                seen.Add(combination);
                yield return combination;
            }
        }
    }

    private static string Join(string language, string? script, string? region)
        => language + (script is null ? string.Empty : "_" + script) + (region is null ? string.Empty : "_" + region);

    // Symfony's formatLocale.
    private static string FormatLocale(string locale)
    {
        var (language, script, region) = Components(locale);
        return Join(language, script, region);
    }

    // Symfony's getLanguageComponents: the tag lower-cased with '_' as '-', matched against
    // ^([a-z]{2,3}|i-[a-z]{5,})(?:-([a-z]{4}))?(?:-([a-z]{2}))?(?:-(.+))?$; an "i-" prefix is dropped, the script is
    // title case and the region upper case. A tag that does not match is the language, lower-cased.
    private static (string Language, string? Script, string? Region) Components(string locale)
    {
        var lower = locale.ToLowerInvariant().Replace('_', '-');
        var match = LanguagePattern().Match(lower);
        if (!match.Success)
            return (lower, null, null);
        var language = match.Groups[1].Value;
        if (language.StartsWith("i-", StringComparison.Ordinal))
            language = language[2..];
        var script = match.Groups[2].Success ? char.ToUpperInvariant(match.Groups[2].Value[0]) + match.Groups[2].Value[1..] : null;
        var region = match.Groups[3].Success ? match.Groups[3].Value.ToUpperInvariant() : null;
        return (language, script, region);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^([a-z]{2,3}|i-[a-z]{5,})(?:-([a-z]{4}))?(?:-([a-z]{2}))?(?:-(.+))?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex LanguagePattern();

    /// <summary>
    /// The languages of an <c>Accept-Language</c> header, best first, formatted as Symfony's <c>getLanguages</c> does:
    /// <c>EN-us</c> is <c>en_US</c>, <c>zh-hant-tw</c> is <c>zh_Hant_TW</c>, <c>i-klingon</c> is <c>klingon</c>; a
    /// language with quality 0 is left out, and a repeated language is listed once.
    /// Equal qualities keep the header's order.
    /// </summary>
    public static IReadOnlyList<string> Languages(string acceptLanguage)
    {
        var entries = new List<(string Language, double Quality, int Index)>();
        var index = 0;
        foreach (var part in acceptLanguage.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var semicolon = part.IndexOf(';');
            var tag = (semicolon < 0 ? part : part[..semicolon]).Trim();
            var quality = 1.0;
            if (semicolon >= 0)
            {
                // Symfony's AcceptHeaderItem: parameters split on ';' and '=' with the spaces around them trimmed
                // ("q = 0.8"), the name case-insensitive, and the quality PHP's (float) cast of the value, so an
                // unreadable "q=abc" is 0 and "q=0.8abc" is 0.8.
                foreach (var parameter in part[(semicolon + 1)..].Split(';', StringSplitOptions.TrimEntries))
                {
                    var equals = parameter.IndexOf('=');
                    if (equals > 0 && parameter[..equals].Trim().Equals("q", StringComparison.OrdinalIgnoreCase))
                        quality = PhpFloat(parameter[(equals + 1)..].Trim().Trim('"'));
                }
            }
            if (tag.Length == 0 || quality <= 0 || !IsLanguageTag(tag))
                continue;
            entries.Add((FormatLocale(tag), quality, index++));
        }
        entries.Sort(static (a, b) => b.Quality != a.Quality ? b.Quality.CompareTo(a.Quality) : a.Index.CompareTo(b.Index));
        // array_values(array_unique(...)): the first of equal languages stays.
        return [.. entries.Select(static e => e.Language).Distinct(StringComparer.Ordinal)];
    }

    // PHP's (float) cast: the longest leading decimal number, else 0.
    private static double PhpFloat(string text)
    {
        var end = 0;
        if (end < text.Length && text[end] is '+' or '-')
            end++;
        while (end < text.Length && char.IsAsciiDigit(text[end]))
            end++;
        if (end < text.Length && text[end] == '.')
        {
            end++;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
                end++;
        }
        return double.TryParse(text.AsSpan(0, end), System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static bool IsLanguageTag(string tag)
    {
        foreach (var c in tag)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_' && c != '*')
                return false;
        }
        return true;
    }
}
