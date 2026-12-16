# Localization

## Localization

Laravel's translator, in the same layout with JSON files: groups in `lang/{locale}/{group}.json` (`messages.welcome`), sentence keys in `lang/{locale}.json`, package lines in `lang/vendor/{package}/...`. The package's targets embed `lang/**/*.json` in the assembly, and the translator reads them once at startup, AOT-clean. LaraNet ships Laravel's English `validation`, `auth`, `pagination` and `passwords` lines; an app's files override them line by line.

```csharp
// AppServiceProvider.Register
services.AddTranslator(options =>
{
    options.AddAssembly(typeof(AppServiceProvider).Assembly); // the embedded lang/ files
    options.SupportedLocales.Add("en");
    options.SupportedLocales.Add("pt");
});

// Routes: SetLocale picks each request's locale from the session ("locale"), the user, then Accept-Language.
router.Web().Middleware<SetLocale>().Group(web => { /* ... */ });
```

```csharp
request.Trans("messages.welcome", ("name", user.Name));   // __('messages.welcome', ['name' => ...])
request.TransChoice("messages.apples", 3);                // trans_choice('messages.apples', 3)
request.SetLocale("pt");                                  // App::setLocale('pt'), for this request only
request.Lang().Number.Currency(12.5m);                    // Number::currency in the request's locale
```

In views, `@lang('messages.welcome')`, `@choice('messages.apples', n)`, `{{ __("...") }}` and `{{ trans_choice("...", n) }}` work as in Blade, HTML-encoded; `{{ __html("...", ("name", v)) }}` writes a line with its own markup and encodes each replacement, and `{!! __(...) !!}` stays raw, replacements included, as in Laravel. A literal key missing from the fallback locale fails the build (LN111), as do replacements that do not match the line (LN112); other locales' missing keys are warnings (LN113). Form requests that implement `ILocalizedFormRequest` get their messages from `validation.json` in the request's locale, with its `custom` and `attributes` sections:

```csharp
public sealed record LoginRequest(string Email, string Password) : ILocalizedFormRequest
{
    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
        => string.IsNullOrWhiteSpace(Email) ? new() { ["email"] = [messages.Get("required", "email")] } : null;
}
```

The locale lives on the request, never in static state, so concurrent requests in different locales do not affect each other. The [parity table](../parity/localization.md) lists every difference from Laravel; the publishing app (`samples/Publishing/Publishing.App/lang/`) is translated into Portuguese.

**Inertia pages** read the lines with [`laravel-vue-i18n`](https://github.com/xiCO2k/laravel-vue-i18n). Share the request's locale and a group of lines; the prop is sent once per locale and version of the lines (a hash, so a deploy that changes a line sends it again), and the client keeps it across visits:

```csharp
[InertiaSharedProps]
public sealed partial class AppSharedProps
{
    public required string Locale { get; init; }

    [ShareTranslations("messages")]                     // also generates TranslationGroups and a TypeScript TranslationKey union
    public required InertiaProp<InertiaTranslations> Translations { get; init; }
}

// HandleInertiaRequests.Share
Locale = request.CurrentLocale(),
Translations = InertiaTranslations.Share(request, AppSharedProps.TranslationGroups),
```

On the client, install the package with the page's lines in `createInertiaApp({ withApp })`, and call `trans('messages.posts.title')` or `transChoice('messages.posts.count', n)`. The publishing app's `resources/js/i18n/` shows the setup: it types the keys, so a key with no line fails `vue-tsc`, and it installs the server's plural and placeholder rules in the package (`laravel.ts`), so the client writes what `request.Trans` and `request.TransChoice` write. `GET /inertia/translations/{locale}` (`InertiaTranslations.Respond`) serves the lines of a supported locale for `loadLanguageAsync`.
