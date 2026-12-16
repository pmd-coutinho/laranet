using System.Collections;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Localization;

/// <summary>
/// The translator bound to one locale: what <c>__()</c>, <c>trans_choice()</c> and the formatting helpers use for a
/// request. Get it with <c>request.Lang()</c>; in a view it is the <c>lang</c> helper.
/// </summary>
/// <remarks>
/// A value type of three references, so passing it around allocates nothing. Without a registered translator
/// (<see cref="Translator"/> is null) only the framework's lines exist (Laravel's English groups and
/// <c>laranet::dates</c>); any other key is returned as it is, replaced, which is what Laravel shows for a key it has
/// no line for.
/// </remarks>
public readonly struct Lang
{
    private readonly TranslatorOptions? _options;
    private readonly string? _locale;

    /// <summary>Binds <paramref name="translator"/> to <paramref name="locale"/>.</summary>
    public Lang(Translator? translator, string locale, TranslatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(locale);
        Translator = translator;
        _locale = locale;
        _options = options;
    }

    /// <summary>The translator, or null when none is registered.</summary>
    public Translator? Translator { get; }

    /// <summary>The locale (Laravel's <c>App::currentLocale()</c>). <c>en</c> for a default value.</summary>
    public string Locale => _locale ?? "en";

    /// <summary>
    /// The locale as an HTML <c>lang</c> value (BCP 47): <c>pt_BR</c> is <c>pt-BR</c>, as Laravel's skeleton writes
    /// <c>str_replace('_', '-', app()-&gt;getLocale())</c>. Use it in <c>&lt;html lang="{{ lang.HtmlLang }}"&gt;</c>.
    /// </summary>
    public string HtmlLang => Locale.Replace('_', '-');

    /// <summary>Whether the locale is <paramref name="locale"/> (Laravel's <c>App::isLocale</c>).</summary>
    public bool IsLocale(string locale) => string.Equals(Locale, locale, StringComparison.Ordinal);

    // Without a registered translator, the framework's own lines (Laravel's English groups, laranet::dates).
    private Translator Lines => Translator ?? FrameworkLines.Default;

    /// <summary><c>__('key', [...])</c>: the line for <paramref name="key"/>, with replacements.</summary>
    public string Get(string key, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Lines.Get(key, replace, Locale);

    /// <summary>
    /// <c>__html('key', [...])</c>: the line as HTML, its own markup kept and each replacement value HTML-encoded.
    /// For a line with trusted markup (<c>"Read the &lt;a href=':url'&gt;guide&lt;/a&gt;"</c>) and values that may hold input.
    /// </summary>
    public Views.TranslatedHtml GetHtml(string key, params ReadOnlySpan<(string Name, object? Value)> replace)
    {
        var (html, text) = Lines.GetHtmlAndText(key, replace, Locale);
        return new(html, text);
    }

    /// <summary><c>trans_choice('key', $n, [...])</c>: the pluralized line for <paramref name="number"/>.</summary>
    public string Choice(string key, long number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Lines.Choice(key, number, replace, Locale);

    /// <inheritdoc cref="Choice(string, long, ReadOnlySpan{ValueTuple{string, object}})"/>
    public string Choice(string key, double number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Lines.Choice(key, number, replace, Locale);

    /// <summary>The pluralized line for the number of <paramref name="items"/>.</summary>
    public string Choice(string key, ICollection items, params ReadOnlySpan<(string Name, object? Value)> replace)
        => Choice(key, (long)(items ?? throw new ArgumentNullException(nameof(items))).Count, replace);

    internal void WriteGetTo(ref Views.HtmlWriter writer, string key, ReadOnlySpan<(string Name, object? Value)> replace)
        => Lines.WriteGetTo(ref writer, key, replace, Locale);

    internal void WriteChoiceTo(ref Views.HtmlWriter writer, string key, long number, ReadOnlySpan<(string Name, object? Value)> replace)
        => Lines.WriteChoiceTo(ref writer, key, number, replace, Locale);

    internal void WriteChoiceTo(ref Views.HtmlWriter writer, string key, double number, ReadOnlySpan<(string Name, object? Value)> replace)
        => Lines.WriteChoiceTo(ref writer, key, number, replace, Locale);

    internal void WriteChoiceTo(ref Views.HtmlWriter writer, string key, ICollection items, ReadOnlySpan<(string Name, object? Value)> replace)
        => WriteChoiceTo(ref writer, key, (long)(items ?? throw new ArgumentNullException(nameof(items))).Count, replace);

    /// <summary>Whether <paramref name="key"/> has a line in this locale or the fallback (Laravel's <c>Lang::has</c>).</summary>
    public bool Has(string key) => Lines.Has(key, Locale);

    /// <summary>Laravel's <c>Number</c> helpers in this locale.</summary>
    public LocalizedNumber Number => new(Locale, _options?.Currency ?? "USD", this);

    /// <summary>A date to format in this locale (Carbon's <c>translatedFormat</c> and <c>diffForHumans</c>).</summary>
    public LocalizedDate Date(DateTimeOffset value) => new(value, this, _options?.TimeProvider ?? TimeProvider.System);

    /// <summary>A date to format in this locale.</summary>
    public LocalizedDate Date(DateTime value) => Date(value.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(value, TimeSpan.Zero) : new DateTimeOffset(value));
}

/// <summary>
/// The locale of a request (Laravel's <c>App::setLocale</c>, <c>App::currentLocale</c>, <c>App::isLocale</c>) and its
/// translations. The locale is stored on the request, never in shared state, so each request has its own.
/// </summary>
public static class RequestLocalization
{
    internal const string LocaleItem = "LaraNet.Locale";

    /// <summary>
    /// Sets the locale for the rest of this request (Laravel's <c>App::setLocale</c>). Throws for a locale with
    /// <c>/</c>, <c>\</c>, <c>..</c> or a NUL character, as Laravel does.
    /// </summary>
    public static void SetLocale(this Request request, string locale)
    {
        ArgumentNullException.ThrowIfNull(request);
        Translator.ValidateLocale(locale);
        request.SetItem(LocaleItem, locale);
    }

    /// <summary>
    /// The request's locale (Laravel's <c>App::currentLocale()</c>): the one set with <see cref="SetLocale"/> (or by
    /// the <see cref="Localization.SetLocale"/> middleware), else the translator's default, else <c>en</c>.
    /// </summary>
    public static string CurrentLocale(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.GetItem<string>(LocaleItem) ?? TranslatorOf(request)?.Locale ?? "en";
    }

    /// <summary>
    /// Whether this request's locale was set (by <see cref="SetLocale"/> or the middleware), rather than being the
    /// translator's default. An error page uses it to negotiate the locale only when nothing has chosen one yet.
    /// </summary>
    public static bool HasLocale(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.GetItem<string>(LocaleItem) is not null;
    }

    /// <summary>The same as <see cref="CurrentLocale"/> (Laravel's <c>App::getLocale()</c>).</summary>
    public static string GetLocale(this Request request) => request.CurrentLocale();

    /// <summary>Whether the request's locale is <paramref name="locale"/> (Laravel's <c>App::isLocale</c>).</summary>
    public static bool IsLocale(this Request request, string locale)
        => string.Equals(request.CurrentLocale(), locale, StringComparison.Ordinal);

    /// <summary>The translator in the request's locale.</summary>
    public static Lang Lang(this Request request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var translator = TranslatorOf(request);
        var locale = request.GetItem<string>(LocaleItem) ?? translator?.Locale ?? "en";
        return new Lang(translator, locale, translator is null ? null : request.Services?.GetService<TranslatorOptions>());
    }

    /// <summary><c>__('key')</c> in the request's locale.</summary>
    public static string Trans(this Request request, string key, params ReadOnlySpan<(string Name, object? Value)> replace)
        => request.Lang().Get(key, replace);

    /// <summary><c>trans_choice('key', $n)</c> in the request's locale.</summary>
    public static string TransChoice(this Request request, string key, long number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => request.Lang().Choice(key, number, replace);

    /// <summary><c>trans_choice('key', $n)</c> in the request's locale.</summary>
    public static string TransChoice(this Request request, string key, double number, params ReadOnlySpan<(string Name, object? Value)> replace)
        => request.Lang().Choice(key, number, replace);

    internal static Translator? TranslatorOf(Request request) => request.Services?.GetService<Translator>();
}
