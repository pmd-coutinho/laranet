# Localization: parity with Laravel 12

M14 compares LaraNet's localization with Laravel 12.x's `Illuminate\Translation` (`Translator`, `FileLoader`, `MessageSelector`), the localization parts of `Illuminate\Validation\Concerns\FormatsMessages`, `Illuminate\Support\Number`, and Carbon's `translatedFormat` and `diffForHumans`. Each row says whether LaraNet behaves the same, differs (with the reason), or leaves the feature out. Read with the [decision record](../decisions/2026-12-15-m14-localization.md).

**Checked against Laravel's own output.** `conformance/m14-laravel/cases.json` (649 cases: `MessageSelector::choose`, `makeReplacements`, `choice`, `get`, `has`, `Number` in eight locales, Carbon's `diffForHumans` and `translatedFormat`, Symfony's `getPreferredLanguage`, the validator's custom messages) was run through Laravel 12.77, Carbon 3 and Symfony under PHP 8.5.13 with ICU 73.2, and the answers are recorded in `recorded/laravel.json`. `LocalizationConformanceM14Tests` runs the same cases through LaraNet, without PHP, and fails on any difference not listed with its reason in `documented-differences.json`. `run-laravel.sh` records them again.

**Status values:** **Same**: same behavior, checked by a test (ported from Laravel's own test where one exists, or compared with Laravel's own output in `conformance/m14-laravel`). **Differs**: a deliberate difference, with the reason. **Extension**: LaraNet does more than Laravel. **Left out**: not provided, with the reason. **Gap**: a difference that is not deliberate, listed so it is not mistaken for parity.

## Files and loading

| Laravel | LaraNet | Status |
|---|---|---|
| `lang/{locale}/{group}.php` returning an array | `lang/{locale}/{group}.json` with an object. Nested objects are nested arrays; a JSON array is a PHP list (keys `0`, `1`, ...). Numbers, booleans and null are skipped (a PHP line is a string). | Differs: JSON instead of PHP, as the roadmap asks. |
| `lang/{locale}.json` (string keys) | The same file. | Same (`GetJson`, `GetJsonForNonExistingJsonKeyLooksForRegularKeys`) |
| Groups in subdirectories (`lang/en/admin/users.php`, key `admin/users.title`) | `lang/en/admin/users.json`, the same key. | Same (`LoadMethodAllowsGroupsInSubdirectories`) |
| Several paths (`addPath`): a later path's lines replace an earlier one's, nested arrays merged by `array_replace_recursive` | `TranslatorOptions.AddPath`, `AddAssembly`: the same order and merge. | Same (`LoadMethodLoadsTranslationsFromAddedPathsAndLaterPathsOverwrite`) |
| JSON paths (`addJsonPath`), read before the paths' own `{locale}.json` | `AddJsonPath`: the same order, so the app's `lang/en.json` wins. | Same (`JsonPathsComeBeforeThePathsOwnJsonFiles`) |
| Package namespaces (`addNamespace`, `package::group.key`), overridden by `lang/vendor/{package}/{locale}/{group}.php` | `AddNamespace(ns, directory)` or `AddNamespace(ns, assembly)`; `vendor/{ns}/...` in any path overrides per key, for registered namespaces only. | Same (`NamespacedLinesAreOverriddenByTheVendorFolderOfAPath`, `AnAppAddsALocaleToTheFrameworkNamespaceThroughVendor`) |
| A missing path is ignored | The same. | Same (`LoadMethodHandlesMissingAddedPath`) |
| Invalid JSON throws `RuntimeException("Translation file [path] contains an invalid JSON structure.")` on first use | `InvalidDataException` with the same text (and the parser's position) at startup. A file in the project's `lang/` folder is also **LN114** at build time, at the file's line and column. | Differs: at startup and at build, not on first use. |
| Files load lazily, one group per locale on first use, cached in the translator | Every file is read once at startup into an immutable catalog; a lookup is two dictionary reads, with no lock and no file access. | Differs: AOT-clean, thread-safe without locks, no I/O on a request. Startup reads every line. |
| Files read from disk | Read from disk (`AddPath`), or **embedded** in the assembly: the LaraNet targets embed `lang/**/*.json` and `AddAssembly` reads them with `Utf8JsonReader` (no reflection, no file access, proven by a Native AOT publish). | Extension |
| `lang:publish` copies the framework's `validation`, `auth`, `pagination` and `passwords` files into `lang/en` | LaraNet ships Laravel's four English files inside `LaraNet.Core` and loads them under the app's lines, per key. An app overrides only the lines it changes. `IncludeFrameworkLines = false` leaves them out. | Differs: no copy to keep in step; the result for a lookup is the same. |
| `Lang::addLines(['group.key' => 'line'], $locale, $namespace)` | `AddLines`: the lines are merged over the file's lines of that group. | Differs: Laravel marks the group loaded and then never reads its file, so other lines of the group disappear. Merging is what an app expects; nothing in Laravel relies on the other behavior. |
| A locale with `/`, `\`, `..` or NUL: "Invalid characters present in locale." | The same check and message (`ArgumentException`), for the default and fallback locales, `request.SetLocale`, `AddLines` and `LocalizedViews`. A request can only select a supported locale (`SetLocale` middleware). | Same (`SetLocaleRejectsPathTraversal`) |

## Lookup and replacements

| Laravel | LaraNet | Status |
|---|---|---|
| `__('key')`, `trans('key')`, `Lang::get('key', $replace, $locale, $fallback)` | `Translator.Get(key, replace...)` and `Get(key, replace, locale, fallback)`; `request.Trans(...)`, `request.Lang().Get(...)`; `__()` and `trans()` in templates. | Same (`GetMethodProperlyLoadsAndRetrievesItem`, `GetMethodProperlyLoadsAndRetrievesItemForFallback`, `HelpersRenderInTheLocaleOfTheEnvironment`) |
| The JSON line first; then the group line in the locale, then in the fallback locale; a missing key returns the key with its replacements applied | The same order. | Same (`GetJson*`, `GetMethod*`) |
| A JSON line that is `""` or `"0"` returns the key (`$line ?: $key`) | The same. | Same (`EmptyJsonLineFallsBackToTheKey`) |
| `get()` of a key that names a group of lines returns the array | `Get` returns the key; `GetGroup` returns the lines as a dictionary. | Differs: `Get` returns a string in C#. |
| `:name`, `:Name` (first letter upper-cased), `:NAME` (upper-cased); the longest search text first; no replacement is replaced again (`strtr`); a later entry for the same text wins | The same, with `("name", value)` tuples. Positional replacements are named `"0"`, `"1"`. | Same (`GetMethodProperlyLoadsAndRetrievesItemWithCapitalization`, `...LongestReplacementsFirst`, `GetJsonHasAtomicReplacements`) |
| A closure value rewrites `<name>...</name>` tags | A `Func<string, string>` value. The Blade check treats a function value as a tag (the line must contain `<name>` and `</name>`), not as a placeholder. | Same (`TagReplacements*`, `V1_AClosureTagReplacementIsNotLN112_AndRenders`, `V1_ATagReplacementWithoutItsTagInTheLineIsLN112`) |
| `Lang::stringable(fn (Carbon $c) => ...)` | `TranslatorOptions.Stringable<T>(...)`. | Same (`GetJsonReplacesWithStringable`) |
| A null value is `""` | The same. | Same (`EmptyFallbacks`) |
| A backed enum is its value; a unit enum its name | A .NET enum is its name. | Differs: a .NET enum's value is a number, which no message wants. |
| `true` is `"1"`, `false` is `""` (PHP's string cast) | `"true"` and `"false"`. | Differs: PHP's cast silently drops `false`; nobody writes a message for it. |
| A float is PHP's string cast (`precision` = 14 significant digits: `1.1 + 2.2` is `3.3`, `1e15` is `1.0E+15`) | The same text, in replacements and in `:count`. Other numbers use the invariant culture. | Same (`M4_FloatsPrintWithPhpsFourteenSignificantDigits`, conformance `replace#*`, `choice#*`) |
| `Lang::has`, `hasForLocale` (no missing-key handler; a line equal to its key counts as missing) | `Has`, `HasForLocale`, the same rules. | Same (`HasMethodReturnsFalseWhenReturnedTranslationIsNull`) |
| A key whose value is an empty array (`'empty' => []`) is missing: `getLine` returns a group only when it has lines | The same: `Has` is false, `Get` returns the key and calls the missing-key handler, `GetGroup` is null. | Same (`N2_AnEmptyGroupIsAMissingKey`, conformance `get#*`, `has#*`) |
| A dotted key below the top level of a group (`['a' => ['b.c' => 'x']]`) cannot be reached by `Arr::get` | The same at run time, and the build check (LN111) agrees. | Same (`N1_ADottedKeyBelowTheTopLevelCannotBeReached_SoItIsLN111`) |
| `Lang::handleMissingKeysUsing(fn ($key, $replace, $locale, $fallback) => ...)`, not called again while it runs | `HandleMissingKeysUsing`, the same arguments; a string it returns is the line. The re-entry guard is per thread, because the callback is synchronous. | Same (`MissingKeyHandlerIsCalledOnceAndCanSupplyTheLine`) |
| `Lang::determineLocalesUsing(fn ($locales) => ...)` | `DetermineLocalesUsing`. | Same (`DetermineLocalesUsingMethod`) |
| `Lang::setFallback`, `setLoaded`, `setSelector`, `setParsedKey` | Set once in `TranslatorOptions` (`FallbackLocale`, `Selector`). The translator is immutable after startup: `GetGroup` hands out read-only dictionaries, so no caller can change a line for later requests. | Differs: no shared mutable state between requests (`N7_GroupsAreReadOnly`). |

## Pluralization

| Laravel | LaraNet | Status |
|---|---|---|
| `trans_choice('key', $number, $replace, $locale)`, `Lang::choice` | `Translator.Choice` (long, double, `ICollection`), `request.TransChoice`, `trans_choice()` and `@choice` in templates. | Same (`ChoiceMethodProperlyLoadsAndRetrievesItemForAnIntAndAFloat`, `ChoiceDirectiveAndTransChoicePluralize`) |
| `:count` is the number unless `count` is given (`isset`, so a null `count` is replaced by the number); a countable counts its items | The same. | Same (`ChoiceMethodProperlyUsesCustomCountReplacement`, `...CountsCollections...`, `N3_ANullCountReplacementIsReplacedByTheNumber`) |
| `localeForChoice`: the requested locale's rule when it has the key itself, else the fallback's | The same. | Same (`ChoiceMethodProperlySelectsLocaleForChoose`) |
| `MessageSelector::choose`: `{n}`, `[a,b]`, `[*,b]`, `[a,*]` conditions; plain `a\|b` segments by plural index; conditions stripped without trimming | A port of `MessageSelector.php`, including PHP's loose comparison between a condition and the number. | Same: every case of Laravel's `TranslationMessageSelectorTest` (`LocalizationSelectorM14Tests.Choose`) |
| `getPluralIndex($locale, $number)` for about 280 locales | The same switch, generated from `MessageSelector.php`. | Same: the output of Laravel's own code, run in PHP 8 for every locale and 32 numbers (negative and fractional included), is the golden file `tests/LaraNet.Tests/Golden/plural-index.txt` |

## Current locale

| Laravel | LaraNet | Status |
|---|---|---|
| `App::setLocale($locale)`, `App::currentLocale()` (`getLocale`), `App::isLocale($locale)` | `request.SetLocale(locale)`, `request.CurrentLocale()` (`GetLocale`), `request.IsLocale(locale)`. Without a request: the translator's default `Locale`. | Differs: the locale belongs to the request. Laravel's is global to the PHP process, which serves one request at a time; a .NET process serves many at once. It is never static or async-local state. Concurrent requests in different locales are tested not to leak (`ConcurrentRequestsInDifferentLocalesDoNotLeak`, `ViewsRenderedConcurrentlyKeepTheirLocale`). |
| `LocaleUpdated` event | None. | Left out: nothing in the app needs it. |
| Locale middleware: none built in; apps write their own from the session, the user (`HasLocalePreference`) or `Accept-Language` | `SetLocale` middleware: the session's `locale` value, then the signed-in user's `IHasLocalePreference.PreferredLocale()`, then `Accept-Language`, then the default. Only supported locales are accepted (by default, the locales that have lines). | Extension: the usual app middleware, built in. |
| `Request::getPreferredLanguage($locales)` (Symfony): languages by quality, each lower-cased and formatted (`PT-br` is `pt_BR`, `zh-hant-tw` is `zh_Hant_TW`), tried as `language_Script_REGION`, `language_Script`, `language_REGION`, `language` against the supported locales in the same form. A quality is read as `AcceptHeaderItem` reads it: the parameter name in any case, spaces around `=` trimmed, the value cast as PHP's `(float)` (`q=abc` is 0, `q=0.8abc` is 0.8) | `SetLocale.PreferredLanguage(header, supported)`, the same rules; the supported locale is returned as the app wrote it. | Same for every match (`M8_*`, `V3_MalformedQualitiesAreReadAsSymfonyReadsThem`, conformance `preferred#*`, malformed headers included). Differs in one step: Symfony returns the first supported locale when nothing matches; LaraNet returns null, so the app's default applies. |

## Blade

| Laravel | LaraNet | Status |
|---|---|---|
| `@lang('key', ['name' => $v])` | `@lang('key', ("name", v))`: Blade's single-quoted key is read as PHP reads it (`\'` and `\\` escapes, a `"` inside allowed); replacements are C# tuples. | Same, with C# replacements (`N9_ASingleQuotedKeyWithADoubleQuoteOrAnEscapeIsReadAsPhpReadsIt`) |
| `@choice('key', $n, [...])` | `@choice('key', n, ...)`. | Same (`ChoiceDirectiveAndTransChoicePluralize`) |
| `{{ __('key') }}`, `{{ trans_choice('key', $n) }}` | `{{ __("key") }}`, `{{ trans_choice("key", n) }}`: C# strings take double quotes. | Same, with C# strings (`HelpersRenderInTheLocaleOfTheEnvironment`, `ChoiceDirectiveAndTransChoicePluralize`) |
| `@lang` and `@choice` echo **raw** | They are **HTML-encoded**, like `{{ }}`. | Differs: in Laravel, `@lang('k', ['name' => $input])` is an XSS hole whenever a replacement holds input. |
| `{!! __('key', [...]) !!}` for a line with markup: the line and its replacements raw | The same: raw, replacements included. Never give it a replacement that can hold input. | Same (`M7_RawEchoOfATranslationStaysRawForLaravelParity`) |
| No safe form for a line with markup | `{{ __html("key", ("name", v)) }}`: the line's own markup is kept and each replacement is HTML-encoded after its `:Name`/`:NAME` form is made; in a quoted attribute the whole text is encoded. The key is checked like `__`. | Extension (`M7_*`, the output-context matrix row `__html()`). An `__html` value used as a replacement of another `__html` is written as its HTML, once (`V5_ANestedHtmlValueIsNotEncodedTwice`); a missing key calls the handler once (`V2_HtmlCallsTheMissingKeyHandlerOnce`). |
| `<html lang="{{ str_replace('_', '-', app()->getLocale()) }}">` in Laravel's skeleton | `lang.HtmlLang`: the locale with `-` for `_`. | Same (`N8_HtmlLangIsABcp47Tag`) |
| `@lang ... @endlang` block | LN101. | Left out: use `@lang('key')`. |
| No build-time checking | A literal key (first argument, or `key:`) with no line in the fallback locale is **LN111** (an error) at the key's line and column; a replacement that is not a placeholder of the line, or, once a replacement is given, a placeholder no replacement fills, is **LN112** (an error); a key another locale lacks, or whose placeholders differ there, is **LN113** (a warning); an invalid JSON file is **LN114**. With no replacement at all, a colon in the line (`:D`, `:hover`) is text, as Laravel replaces only the names it is given. See [the dialect](../views/blade-dialect.md#translations). | Extension |

## Validation messages

| Laravel | LaraNet | Status |
|---|---|---|
| Messages from `lang/{locale}/validation.php` | From `lang/{locale}/validation.json`, the framework's English lines underneath. An `ILocalizedFormRequest` gets the request's `ValidationMessages`; the dispatcher passes them. | Same (`ValidationMessagesUseLaravelsLines`, `PortugueseMessagesComeFromTheLocale`) |
| Order (`getCustomMessageFromTranslator`): for a size rule the keys `custom.{attribute}.{rule}.{type}` then `custom.{attribute}.{rule}`, each tried as an exact line and then against the wildcard custom keys (`*.max.string`, `items.*.name`) before the next key; then `{rule}.{type}` for size rules, then `{rule}` | `ValidationMessages.Get(rule, attribute, [type], replace...)`, the same order: a typed wildcard beats an untyped exact line. Rule names are snake-cased. | Same (`M3_ATypedWildcardCustomMessageBeatsAnUntypedExactOne`, `CustomMessagesWinAndWildcardsMatch`, conformance `validation#*`, which runs Laravel's Validator) |
| `attributes` section names an attribute in messages | The same, with `:attribute`, `:Attribute` and `:ATTRIBUTE`. | Same (conformance `validation#5`) |
| An attribute without an `attributes` entry is humanized: `display_name` becomes "display name" | Kept as the field name: "The display_name field is required." | Differs: the JSON API's existing messages, the `samples/` contract and the Minimal API twin use the field name. Add an `attributes` entry for a friendlier name. |
| Laravel's English `validation`, `auth`, `pagination` and `passwords` files | Shipped in `LaraNet.Core` as JSON: identical line for line, apart from the added `validation.binding` section. | Same (`FrameworkLinesAreLaravelsEnglishFilesLineForLine`, which compares every line with the arrays PHP loaded from `illuminate/translation/lang/en`) |
| LaraNet's binding messages (query strings and forms) | `validation.binding.*` (whole number, GUID, date, date and time, one of, given once, invalid), with `required`, `boolean` and `numeric` taken from Laravel's identical lines. Without a translator the dispatcher uses the same English literals as before M14. | Extension. No existing English message changed: where Laravel's wording differs (`integer`, `uuid`, `date_format`, `enum`), LaraNet keeps its own line under `binding`. |
| `Validator::replacer`, custom rule objects' messages, `:input`, `:values` built by the validator | LaraNet has no rule engine: a form request builds its messages and passes the replacements. | Left out: outside M14. |

## Number

Laravel's `Number` uses PHP's intl (ICU). LaraNet uses .NET's culture data, which comes from ICU on Linux, macOS and Windows 10+, and fills in what .NET does not expose: ICU's half-to-even rounding of the double's shortest form, the no-break space ICU puts between a number and its symbol (`12,50 €`, `2 %`, written U+00A0 where .NET writes a plain space), and ICU's symbols for foreign currencies. With `InvariantGlobalization` every locale formats as the invariant culture. Under Native AOT, ICU formatting works when the app keeps `InvariantGlobalization=false` and the host has `libicu`: the AOT proof's ICU variant checks `pt` numbers, currency and dates against Laravel's output ([log](../evidence/m14-lang/aot-icu-publish.log)). Every row marked Same is compared with Laravel's output in en, pt, pt_BR, es, de, fr, it and nl (conformance `number#*`).

| Laravel | LaraNet | Status |
|---|---|---|
| `format($n, $precision, $maxPrecision, $locale)` | `Number.Format`, `lang.Number.Format`. Rounds the double's shortest decimal form half to even, as ICU. A negative number that rounds to zero keeps its sign, as ICU does (`format(-0.4, 0)` is `-0`, `percentage(-0.001)` is `-0%`, `currency(-0.004)` is `-$0.00`). | Same (`Format`, `FormatWithDifferentLocale`, `V4_ANegativeNumberThatRoundsToZeroKeepsItsSignAsInIcu`, conformance `number#*#51-59`) |
| `parse`, `parseInt`, `parseFloat` | The same names; null where Laravel returns false. ICU parses leniently and returns the valid prefix (`parse("1.234,5")` in en is `1.234`); LaraNet parses strictly and returns null for text that is not a number in the locale. | Differs: a strict parse does not turn a number written for another locale into a wrong value. |
| `percentage($n, $precision, $maxPrecision, $locale)`: ICU formats `$n / 100` | `Number.Percentage`: the same division and half-to-even rounding (`percentage(2.5)` is `2%`, `percentage(0.12345, 4)` is `0.1235%`). | Same (`ToPercent`, `M1_PercentageRoundsHalfToEvenAsIcuDoes`, conformance) |
| `currency($n, $in, $locale, $precision)` | `Number.Currency`; `lang.Number.Currency` uses `TranslatorOptions.Currency`. Half-to-even rounding, the locale's pattern, the currency's decimals (none for JPY, KRW, ...), the locale's own currency symbol from .NET, and for another currency ICU's symbol in the locale's language: `US$ 12,50` in pt, `12,50 US$` and `12,50 GBP` in es, `12,50 $US` in fr, `CHF 12.50` in en. | Same for en, pt, es, fr, de, it and nl with USD, EUR, GBP, JPY, BRL, CHF, CAD, AUD, CNY, INR, KRW, MXN, SEK, NOK, DKK and PLN (`M2_*`, conformance). Gap: another language with a foreign currency gets a common symbol (`$`, `€`, `£`, `¥`, `R$`, `CA$`, `A$`, ...) or the ISO code; the table is generated from PHP by `conformance/m14-laravel/currency-symbols.php` and can be extended. Symbols vary with the language only, not the region (ICU's en_CA writes `US$`). |
| `fileSize` (English units) | `Number.FileSize`, the same loop and units. | Same (`BytesToHuman`) |
| `forHumans`, `abbreviate` (English words in every locale) | The same algorithm; through `lang.Number` the words are lines (`laranet::numbers.*`), in English and Portuguese, so Portuguese gets `1,5 milhões`. `Number.ForHumans` without a `Lang` gives Laravel's English words. | Same in English (`ToHuman`, `Abbreviate`, conformance); Extension for Portuguese (documented difference `number#pt#14-17`) |
| `ordinal` (ICU, any locale) | English suffixes; `º` for Portuguese, Italian and Galician; `.º` for Spanish; `er`/`e` for French; `e` for Dutch; `.` for German, Danish, Norwegian and the like; other locales get the number. | Same for en, pt, es, fr, de, it and nl (`M9_OrdinalsMatchIcu`, conformance). Gap for other languages: .NET has no ordinal rules. |
| `spell`, `spellOrdinal` (ICU, any locale) | English words only; other locales get the formatted number (`spell`) or the ordinal (`spellOrdinal`). | Same in English (conformance). Gap for other languages: .NET has no number spell-out (documented difference `number#*#23-26`). |
| `Number::useLocale`, `withLocale`, `useCurrency`, `defaultLocale` | Not provided. The locale is the request's (`lang.Number`) or an argument; the currency is `TranslatorOptions.Currency` or an argument. | Differs: these set static state shared by all requests. |
| `clamp`, `pairs`, `trim` and other helpers without a locale | Not provided. | Left out: not localization. |

## Dates

| Carbon | LaraNet | Status |
|---|---|---|
| `translatedFormat('l, j F Y')` | `lang.Date(value).TranslatedFormat(...)`: PHP's format characters, with day and month names from the locale (ICU) and `\` escapes. | Same in en and pt for `l, j F Y`, `D, d M y`, `jS F`, `g:i a A`, `N w z W t L o`, `c` and `r` (conformance `fmt#*`). Other locales: Carbon's own locale files can differ from ICU in a few abbreviations. |
| `diffForHumans()`, against now or another date; short form; `parts` | `DiffForHumans(other, shortForm, parts)`: years to seconds, "ago"/"from now" against now, "before"/"after" against another date, in English and Portuguese (`laranet::dates.*`). Now comes from `TranslatorOptions.TimeProvider`. | Same for these options in en and pt (`DiffForHumans*`, conformance `diff*#*`). Gap: Carbon's other options (`join`, `minimumUnit`, `syntax` constants, `aUnit`) are not provided. |
| Carbon's 200+ locales | English and Portuguese lines; add `lang/vendor/laranet/{locale}/dates.json` for another. | Differs: lines for the locales the app has. |

## Inertia

| laravel-vue-i18n | LaraNet | Status |
|---|---|---|
| The current locale and its lines shared with Vue pages | Not yet. | Waits for M11. |
