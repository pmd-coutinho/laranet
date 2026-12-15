using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Localization;

/// <summary>
/// Settings for <c>services.AddTranslator(...)</c>: Laravel's <c>app.locale</c> and <c>app.fallback_locale</c>, where
/// the lines come from, and the translator's hooks. Every setting applies at startup; nothing changes afterwards.
/// </summary>
public sealed class TranslatorOptions
{
    private readonly List<Action<TranslationCatalogBuilder>> _sources = [];
    private readonly Dictionary<Type, Func<object, string>> _stringable = [];

    /// <summary>The default locale, used when a request sets none (Laravel's <c>app.locale</c>). Default <c>en</c>.</summary>
    public string Locale { get; set; } = "en";

    /// <summary>The locale searched when the current one lacks a line (Laravel's <c>app.fallback_locale</c>). Default <c>en</c>.</summary>
    public string? FallbackLocale { get; set; } = "en";

    /// <summary>
    /// Whether to load the framework's lines first: Laravel's English <c>validation</c>, <c>auth</c>,
    /// <c>pagination</c> and <c>passwords</c> groups, and the <c>laranet::dates</c> lines that
    /// <see cref="LocalizedDate.DiffForHumans"/> uses. Default true; the application's lines override them per key.
    /// </summary>
    public bool IncludeFrameworkLines { get; set; } = true;

    /// <summary>
    /// The locales a request may switch to: what <see cref="SetLocale"/> accepts from the session, the user and
    /// <c>Accept-Language</c>. Empty means every locale that has lines.
    /// </summary>
    public IList<string> SupportedLocales { get; } = [];

    /// <summary>The session key <see cref="SetLocale"/> reads. Default <c>locale</c>.</summary>
    public string SessionKey { get; set; } = "locale";

    /// <summary>The currency <c>Currency</c> of <see cref="LocalizedNumber"/> uses when none is given (Laravel's default, <c>USD</c>).</summary>
    public string Currency { get; set; } = "USD";

    /// <summary>The clock <see cref="LocalizedDate.DiffForHumans"/> compares with. Default <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>The plural selector. Default <see cref="MessageSelector.Default"/>.</summary>
    public MessageSelector Selector { get; set; } = MessageSelector.Default;

    internal MissingTranslationKeyHandler? MissingKeyHandler { get; private set; }

    internal Func<IReadOnlyList<string>, IEnumerable<string>>? DetermineLocales { get; private set; }

    /// <summary>
    /// Loads the files embedded in <paramref name="assembly"/>: the package's targets embed <c>lang/**/*.json</c>
    /// with the logical name <c>laranet/lang/...</c>, so pass the application's assembly
    /// (<c>typeof(Program).Assembly</c>).
    /// </summary>
    public TranslatorOptions AddAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        _sources.Add(b => b.AddAssembly(assembly));
        return this;
    }

    /// <summary>Loads a folder laid out like Laravel's <c>lang</c> folder (Laravel's <c>addPath</c>).</summary>
    public TranslatorOptions AddPath(string directory)
    {
        _sources.Add(b => b.AddPath(directory));
        return this;
    }

    /// <summary>Loads a folder of <c>{locale}.json</c> files (Laravel's <c>addJsonPath</c>, <c>loadJsonTranslationsFrom</c>).</summary>
    public TranslatorOptions AddJsonPath(string directory)
    {
        _sources.Add(b => b.AddJsonPath(directory));
        return this;
    }

    /// <summary>Loads a package's lines, read as <c>namespace::group.key</c> (Laravel's <c>loadTranslationsFrom</c>).</summary>
    public TranslatorOptions AddNamespace(string ns, string directory)
    {
        _sources.Add(b => b.AddNamespace(ns, directory));
        return this;
    }

    /// <summary>Loads a package's lines embedded in <paramref name="assembly"/>, read as <c>namespace::group.key</c>.</summary>
    public TranslatorOptions AddNamespace(string ns, Assembly assembly, string prefix = TranslationCatalogBuilder.ResourcePrefix)
    {
        _sources.Add(b => b.AddNamespace(ns, assembly, prefix));
        return this;
    }

    /// <summary>Adds lines in code, keyed <c>group.item</c> (Laravel's <c>Lang::addLines</c>).</summary>
    public TranslatorOptions AddLines(IReadOnlyDictionary<string, string> lines, string locale, string ns = "*")
    {
        _sources.Add(b => b.AddLines(lines, locale, ns));
        return this;
    }

    /// <summary>Calls <paramref name="handler"/> for a missing key (Laravel's <c>Lang::handleMissingKeysUsing</c>).</summary>
    public TranslatorOptions HandleMissingKeysUsing(MissingTranslationKeyHandler? handler)
    {
        MissingKeyHandler = handler;
        return this;
    }

    /// <summary>Chooses the locales searched for a line, given the locale and the fallback (Laravel's <c>Lang::determineLocalesUsing</c>).</summary>
    public TranslatorOptions DetermineLocalesUsing(Func<IReadOnlyList<string>, IEnumerable<string>>? callback)
    {
        DetermineLocales = callback;
        return this;
    }

    /// <summary>Formats replacement values of type <typeparamref name="T"/> (Laravel's <c>Lang::stringable</c>).</summary>
    public TranslatorOptions Stringable<T>(Func<T, string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _stringable[typeof(T)] = value => handler((T)value);
        return this;
    }

    /// <summary>Builds the catalog and the translator.</summary>
    public Translator Build()
    {
        var builder = new TranslationCatalogBuilder();
        if (IncludeFrameworkLines)
            FrameworkLines.AddTo(builder);
        foreach (var source in _sources)
            source(builder);
        return new Translator(builder.Build(), Locale, FallbackLocale, MissingKeyHandler, DetermineLocales,
            new Dictionary<Type, Func<object, string>>(_stringable), Selector);
    }
}

/// <summary>The lines LaraNet ships: Laravel's English groups and the <c>laranet</c> namespace.</summary>
internal static class FrameworkLines
{
    internal const string Prefix = "laranet/framework/lang/";
    internal const string NamespacePrefix = "laranet/framework/ns/laranet/";

    public static void AddTo(TranslationCatalogBuilder builder)
    {
        var assembly = typeof(FrameworkLines).Assembly;
        builder.AddAssembly(assembly, Prefix);
        builder.AddNamespace("laranet", assembly, NamespacePrefix);
    }

    // Built once, then only read: the framework's English lines for code that runs without a registered translator
    // (ValidationMessages.Default).
    private static readonly Lazy<Translator> s_default = new(static () =>
    {
        var builder = new TranslationCatalogBuilder();
        AddTo(builder);
        return new Translator(builder.Build(), "en", "en");
    });

    public static Translator Default => s_default.Value;
}

/// <summary>Registers the translator.</summary>
public static class TranslatorServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="Translator"/> (built once, at the first resolve), its <see cref="TranslatorOptions"/>
    /// and the <see cref="SetLocale"/> middleware. Load the application's lines with
    /// <see cref="TranslatorOptions.AddAssembly"/> or <see cref="TranslatorOptions.AddPath"/>.
    /// </summary>
    public static IServiceCollection AddTranslator(this IServiceCollection services, Action<TranslatorOptions>? configure = null)
    {
        var options = new TranslatorOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(static sp => sp.GetRequiredService<TranslatorOptions>().Build());
        services.TryAddSingleton<SetLocale>();
        return services;
    }

    /// <summary>Builds the translator now, so an invalid translation file stops the start instead of the first request.</summary>
    public static Translator WarmTranslator(this IServiceProvider services) => services.GetRequiredService<Translator>();
}
