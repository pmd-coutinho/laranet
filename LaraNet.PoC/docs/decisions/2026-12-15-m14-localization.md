# M14 · Localization with Laravel parity

15 December 2026 · branch `pmd-coutinho/m14-lang`, from `main` at `e445008`. Not committed yet. Revised the same day after an independent review: see [Review](#review).

**Status: implemented, benchmarks pending.** Translations, pluralization, the per-request locale, build-time key checks in Blade, localized validation messages, and `Number` and date formatting are built and tested. The publishing app is translated into Portuguese (`pt`). The Inertia item waits for M11. The benchmarks (a translated page against the untranslated page, and LaraNet's lookup against ASP.NET Core `IStringLocalizer` over `.resx`) run at the end, with the other benchmarks. Nothing here measures throughput; one unit test (review n6) checks that a line without a placeholder allocates nothing.

The behavior is compared with Laravel 12.x row by row in the [parity table](../localization/parity.md), and case by case with Laravel's own output: 649 cases recorded from PHP in [`conformance/m14-laravel`](../../conformance/m14-laravel/), compared by `LocalizationConformanceM14Tests` without PHP. This record covers what was built, the decisions behind it, and the evidence.

## Question and scope

**Can LaraNet match Laravel's translations, pluralization and locale formatting, AOT-clean and without per-request shared state?**

Pass criteria, from the [roadmap](../../ROADMAP.md#m14--localization-with-laravel-parity) and the task:

- A parity table, written first, with no unexplained gaps.
- Laravel's `MessageSelector` and `Translator` tests ported as parity tests, with the per-locale plural rules.
- JSON files in `lang/{locale}/{group}.json` and `lang/{locale}.json`, loaded AOT-clean.
- `@lang`, `@choice`, `__()` and `trans_choice()` source-generated in Blade. A literal key missing from the fallback locale fails the build at the template's line and column with a new diagnostic. A placeholder mismatch is also a diagnostic. Keys missing from other locales are reported but do not fail the build.
- `IFormRequest` messages from `validation.json`, with `attributes` and `custom`. Existing English messages stay byte-identical unless Laravel's wording differs, and every wording change is recorded.
- A per-request locale from the session, the user, then `Accept-Language`, stored per request and never in static mutable state. A test shows that concurrent requests in different locales do not leak.
- The publishing app translated into a second locale.
- A zero-warning Release build, every test passing, and a clean Native AOT proof.

## What was built

| Part | Files |
|---|---|
| Parity table | [`docs/localization/parity.md`](../localization/parity.md) |
| Runtime (`LaraNet.Core.Localization`) | `src/LaraNet.Core/Localization/`: `MessageSelector` (Laravel's selector and plural rules), `TranslationJson` (reads line files, AOT-clean), `TranslationCatalog` (immutable lines by locale, namespace and group, built once), `Translator` (`Get`, `Choice`, `GetGroup`, `Has`, the fallback, the missing-key hook, `ParseKey`, replacements), `TranslatorOptions` (`AddTranslator`, embedded and folder sources, supported locales, currency, `TimeProvider`), `Lang` (a translator bound to one locale) and `RequestLocalization` (`SetLocale`, `CurrentLocale`, `IsLocale`, `Trans`, `TransChoice` on the request), `SetLocale` middleware and `IHasLocalePreference`, `ValidationMessages` and `ILocalizedFormRequest`, `Number`, `LocalizedDate` (`TranslatedFormat`, `DiffForHumans`), `LocalizedViews` (render a view in a locale outside a request), `LocalizedValidation` (called by the generated dispatchers) |
| Framework lines | `src/LaraNet.Core/Localization/lang/en/{validation,auth,pagination,passwords}.json` (Laravel's English files, plus `validation.binding.*` for LaraNet's binding messages), `lang-laranet/{en,pt}/{dates,numbers}.json` (the `laranet::` namespace) |
| Blade | `Template`: `__`, `__html` (returns `TranslatedHtml`, a sealed `HtmlContent` with an internal constructor), `trans`, `trans_choice` and `lang`. The parser turns `@lang` and `@choice` into echoes. The emitter writes each translation echo for its HTML context. `TranslationLines.cs` reads the app's line files in the generator, with a small JSON parser that reports positions. `BladeSemanticCheck` reports LN111–LN113, and `BladeViewGenerator` reports LN114. |
| Dispatchers | `RouteDispatcherGenerator` and `.Query`: validation, required-field and binding messages go through `LocalizedValidation`, which uses the request's locale when a translator is registered and the previous English literals otherwise. |
| MSBuild | `buildTransitive/LaraNet.Core.targets`: `LaraNetLangRoot` (default `lang/`), `LaraNetFallbackLocale` (default `en`), line files as `AdditionalFiles` and as embedded resources (`laranet/lang/...`), `dotnet watch`, opt-out with `EnableLaraNetLang=false`. |
| Publishing app | `src/PoC.App/lang/` (`en` and `pt`: `messages`, `validation`, `auth`, `pagination`, `passwords`, and `pt.json`), every view translated, a language switch (`POST /locale`, `LocaleController`, `LocaleRequest`), `SetLocale` on the web group, translated form requests and controller messages, a file size and received date on the upload page. |
| Tests | `LocalizationSelectorM14Tests` (Laravel's `MessageSelectorTest` data, a golden plural index for every locale from real PHP in `Golden/plural-index.txt`), `LocalizationTranslatorM14Tests` (Laravel's `TranslationTranslatorTest` and `TranslationFileLoaderTest` ported, embedded resources, framework lines, vendor overrides, `ValidationMessages`), `LocalizationBladeM14Tests` (rendering, LN111–LN114, the dialect, MSBuild options), `LocalizationRuntimeM14Tests` (`Number`, dates, `SetLocale`, HTTP contract tests in both locales, byte-identical English, two concurrency tests), `LocalizationConformanceM14Tests` (LaraNet against the recorded PHP output, and the framework lines against Laravel's files), `LocalizationReviewM14Tests` (one test or more per review finding) |
| Laravel conformance | `conformance/m14-laravel/`: `composer.json` and `composer.lock` (illuminate/translation, validation and support v12.77.0, nesbot/carbon 3, symfony/http-foundation), `cases.json`, `laravel.php`, `currency-symbols.php`, `run-laravel.sh` (`nix shell nixpkgs#php nixpkgs#phpPackages.composer -c ./run-laravel.sh`), `recorded/laravel.json` and `recorded/currency-symbols.txt`, `documented-differences.json` (`vendor/` is ignored) |
| AOT proof | `tests/LaraNet.Views.AotProof/`: line files, a `lang` page (`@lang`, `@choice`, `__()`, `__html()`, `lang.Number`, `lang.HtmlLang`), `AddTranslator`, a `/lang` route under `SetLocale`, checks in `pt` and `en` |
| Docs | [`docs/views/blade-dialect.md`](../views/blade-dialect.md#translations) (new "Translations" section, LN111–LN114), `src/LaraNet.Core/README.md` (new "Localization" section), [AOT publish log](../evidence/m14-lang/aot-publish.log) |

### Shared files touched

The edits to files other milestones also change are small and additive:

- `src/LaraNet.Core/LaraNet.Core.csproj` (embedded framework lines), `buildTransitive/LaraNet.Core.targets` (the lang items, after the views items), `Views/Template.cs` (five helpers), `Views/ViewEnvironment.cs` (one virtual `Lang` property), `Web/WebViews.cs` (its override), `Views/HtmlContent.cs` (`TranslatedHtml`), `Views/HtmlWriter.cs` (an internal `Encode`), `README.md`.
- `src/LaraNet.Generators/LaraNet.Generators.csproj` (links Core's English lines as resources), the Blade generator files (`BladeSyntax`, `BladeParser`, `BladeEmitter`, `BladeModels`, `BladeSemanticCheck`, `BladeViewGenerator`), `RouteDispatcherGenerator.cs` and `RouteDispatcherGenerator.Query.cs`.
- `src/PoC.Data/Contracts.cs`: an optional message delegate on the draft requests' `Validate`. Without it, the English text is unchanged.
- Tests: `BladeGeneratorHarness` (lang files), `BladeOutputContextMatrixM10Tests` (the new constructs, `__html()` included), `BladeEscapingM10Tests` (`TranslatedHtml` added to the list of trusted-HTML types), and `FormNullabilityM62Tests`, `QueryBindingM62Tests` and `QueryBindingReviewM62Tests`, which compare generated text and now expect the `LocalizedValidation` calls.
- `ROADMAP.md`: the M14 section and status row only.

### Diagnostic numbers

| Id | Severity | When |
|---|---|---|
| LN111 | Error | A literal key has no line in the fallback locale. |
| LN112 | Error | A replacement the line does not use, or, once a replacement is given, a placeholder no replacement fills. |
| LN113 | Warning | Another locale lacks the key, or its placeholders differ. |
| LN114 | Error | A line file in `lang/` is not valid JSON (at the file's line and column). |

`main` stops at LN110. The M11 worktree uses LN120–LN123 and M13 adds none, so the numbers do not collide. The AOT proof treats warnings as errors, which is why it ships a complete `pt/validation.json`. An app that wants LN113 quiet can lower its severity in `.editorconfig`.

## Decisions

1. **Lines are read once into an immutable catalog.** Laravel loads a group lazily on first use and caches it in the translator. A shared, lazily filled cache needs locks under concurrent requests, and file access on a request. The catalog is built at startup, and a lookup is two dictionary reads with no lock. The cost: startup reads every line.
2. **The locale belongs to the request.** It is a request item (`LaraNet.Locale`), read through `request.CurrentLocale()`. It is never stored in static or `AsyncLocal` state. Laravel's `App::setLocale` is process-global because PHP serves one request per process. Two tests run 400 and 200 concurrent requests in alternating locales and check each response. The missing-key hook's re-entry guard is `[ThreadStatic]`: it holds no locale, only a flag for the duration of one synchronous call.
3. **Lines are embedded resources, and the framework's English lines ship in Core.** The targets embed `lang/**/*.json`, so a Native AOT binary needs no files beside it. Shipping Laravel's `validation`, `auth`, `pagination` and `passwords` files in `LaraNet.Core`, under the app's lines, replaces `lang:publish`. An app overrides only the lines it changes, and nothing has to be kept in step with the framework.
4. **No English message changed.** LaraNet's binding messages (whole number, GUID, date and so on) differ from Laravel's `integer`, `uuid` and `date_format` lines, so they keep their own wording under `validation.binding.*`. `required`, `boolean` and `numeric` were already Laravel's wording. The publishing app's draft and attachment messages live in its `en/validation.json` `custom` section with their current text. Tests compare the English responses byte for byte, with and without a translator.
5. **`:attribute` is not humanized.** Laravel turns `display_name` into "display name". The JSON API's messages, the `samples/` contract and the Minimal API twin all use the field name, so LaraNet keeps it. An `attributes` entry gives a friendlier name.
6. **`@lang` and `@choice` are HTML-encoded; `__html` is the safe form for a line with markup.** In Laravel they echo raw, which is an XSS hole whenever a replacement holds input. `{!! __(...) !!}` stays raw, replacements included, for Laravel parity. `{{ __html("key", ...) }}` keeps the line's own markup (the line comes from the application's files) and HTML-encodes each replacement after its `:Name`/`:NAME` form is made; in a quoted attribute it encodes everything. It returns `TranslatedHtml`, whose constructor is internal, so application code still cannot turn a string into trusted HTML. The home page's intro keeps `{!! __("...") !!}`, because its replacement is a `<code>` element written in the template. The block form `@lang ... @endlang` is left out (LN101): `@lang('key')` covers it.
7. **Only literal keys are checked at build time.** A key built at run time cannot be checked; it falls back to the key itself, as in Laravel. Sentence keys (`__("Some sentence.")`) must exist in the fallback locale's `lang/en.json`, like group keys. An app that uses sentences as their own English text can lower LN111's severity.
8. **`Get` returns a string.** A key naming a group returns the key, and `GetGroup` returns the lines. Enums print their name, and booleans print `true` and `false`. PHP's casts (an enum's backing value, `"1"` and `""`) do not suit a message. `AddLines` merges over the file's lines; Laravel's replaces the group, which no app relies on.
9. **`Number` has no static defaults.** `Number::useLocale` and `useCurrency` set static state shared by every request. The locale comes from the request (`lang.Number`) or an argument, and the currency from `TranslatorOptions.Currency` or an argument. Rounding is half to even on the double's shortest decimal form, as ICU does, so `$5.325` is `$5.32` and `percentage(2.5)` is `2%` as in Laravel; `percentage` divides by 100 first, as Laravel does before ICU rounds (`percentage(0.12345, 4)` is `0.1235%`).
10. **`SetLocale` resolves session, then user, then `Accept-Language`.** The user is any `IHasLocalePreference`. When nothing matches, it uses the app's default; Symfony returns the first supported locale. Error pages written before `SetLocale` runs (404, 419) resolve the locale themselves, so they are translated too; a locale already set (by the middleware or by the controller) is kept.
11. **The JSON API's request types take an optional message delegate.** `PoC.Data` has no reference to the translator. The draft requests take an optional `Func` that builds a message from a rule and its replacements. Without one, they return the existing English text.
12. **JSON output escapes non-ASCII with upper-case hex.** `System.Text.Json` writes `\u00E9` where PHP writes `\u00e9`. Both parse to the same text, and the tests compare parsed values.

13. **ICU's output is matched where .NET's culture data differs from it.** .NET's currency and percent patterns write a plain space where ICU writes a no-break space (U+00A0), and .NET knows only a culture's own currency symbol. LaraNet writes U+00A0, inserts it after a symbol that ends with a letter (`CHF 12.50`), and takes a foreign currency's symbol from a table generated from PHP's intl for seven languages and sixteen currencies (`US$ 12,50` in pt, `12,50 GBP` in es). Laravel prints what ICU prints, so matching ICU is matching Laravel.
14. **A template local named `lang` shadows the helper.** The request-use check is syntactic. It now tracks the variables a `@foreach`, `@forelse` or `@for` declares, and lambda and query parameters, so `@foreach (var lang in Model)` no longer withholds `Render(model)`. A `lang` read outside such a scope still counts, as before.
15. **A conformance suite against Laravel's own code is kept in the repository.** The reviewer's comparison with Laravel, Carbon and Symfony was reproducible, so it is kept the way M11 keeps its Laravel app: `conformance/m14-laravel` holds the cases, the PHP script, the composer lock and the recorded answers. Tests compare without PHP. Each deliberate difference is listed with its reason, and a listed case that starts to match fails the test, so the list cannot go stale.

## Wording changes

None. Every existing English message is byte-identical. Where Laravel's wording differs, LaraNet kept its own (decision 4).

## Parity gaps

The [parity table](../localization/parity.md) lists every difference with its reason; `conformance/m14-laravel/documented-differences.json` lists the cases where LaraNet's output differs from Laravel's. The gaps that are not deliberate:

- `Number::spell` and `spellOrdinal` use ICU's spell-out rules, which .NET does not expose: LaraNet spells English only.
- `Number::ordinal` is matched for en, pt, es, fr, de, it and nl; other languages get the number.
- A foreign currency's symbol is ICU's for en, pt, es, fr, de, it and nl and sixteen currencies; another language or currency gets a common symbol or the ISO code. Symbols follow the language, not the region.
- Carbon's `diffForHumans` options `join`, `minimumUnit`, `syntax` and `aUnit` are not provided. Date lines ship for English and Portuguese only; other locales add `lang/vendor/laranet/{locale}/dates.json`.
- `translatedFormat` uses ICU's day and month names. They match Carbon in English and Portuguese (recorded cases); Carbon's own files can differ in a few abbreviations in other locales.
- `pt_BR` uses Laravel 12's English plural rule, so 0 is plural. This matches Laravel, as the golden data from PHP shows, but differs from CLDR.

Deliberate differences found by the conformance suite: a bool replacement prints `true`/`false` (decision 8); `Number.Parse` is strict where ICU returns a valid prefix; `lang.Number.ForHumans` translates its units in Portuguese.

## Checks and evidence

| Check | Result |
|---|---|
| `taskset -c 0-7,10-31 dotnet build -c Release --no-incremental` | 0 warnings, 0 errors |
| `taskset -c 0-7,10-31 dotnet test tests/LaraNet.Tests -c Release` | 2,098 passed, 0 failed, none aborted (1,417 before M14; 2,000 before the review fixes; 2,086 before Verification 1). After rebasing onto M13 (`457a2de`), `dotnet test LaraNet.PoC.sln -c Release` with `laranet-redis` running: 2,353 passed, 0 failed, none aborted; both AOT proofs re-run with the same sizes |
| Native AOT publish of `tests/LaraNet.Views.AotProof` (in `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib`) | Exit 0, 0 warnings, and the binary's run, which renders the `lang` page in `pt` and `en` and prints `OK ... under Native AOT (single native binary)`, exit 0 ([log](../evidence/m14-lang/aot-publish.log), re-run after Verification 1). |
| The same publish with `-p:LaraNetIcu=true` (`InvariantGlobalization=false`) | Exit 0, 0 warnings, and the run checks the `pt` page against Laravel's recorded output (`1.234,5`, `2%`, `-CHF 1.234,50`, `R$ 12,50`, `-0%`, `terça-feira, 15 dezembro 2026`), exit 0 ([log](../evidence/m14-lang/aot-icu-publish.log)). It needs the host's `libicu`, which the binary loads at run time (ICU 78.3 here). |
| `git diff --check` | Clean |

The AOT proof's binary is 13,071,424 bytes with invariant globalization (13,026,144 before Verification 1, 12,943,376 before the review fixes) and 13,248,592 bytes with ICU; M10's was 9,165,664. The growth comes from the proof now registering the translator and `SetLocale` and rendering `@lang`, `@choice`, `__()`, `__html()`, `lang.Number` and `lang.Date`. The default variant sets `InvariantGlobalization`, so it formats with the invariant culture in both locales and proves the translator, the embedded lines and the helpers AOT-clean. The ICU variant (`-p:LaraNetIcu=true`) proves ICU's locale formatting under Native AOT too, with one requirement: the host must have `libicu` installed, because .NET loads it at run time and does not link it into the binary. An app that cannot rely on it keeps `InvariantGlobalization` and gets invariant formatting in every locale.

The PHP golden data was produced under PHP in a temporary `nix shell nixpkgs#php` (PHP 8.5.13, ICU 73.2): the plural indexes for every locale (`Golden/plural-index.txt`), and the conformance cases (`conformance/m14-laravel/recorded/laravel.json`), which `run-laravel.sh` regenerates. No service containers were created; `laranet-pg` was used as is by the existing database tests.

## Decision

Implemented. Keep or revise after the benchmarks:

- a translated page against the same page untranslated, under the [comparison rules](../../ROADMAP.md#comparison-rules);
- LaraNet's lookup against ASP.NET Core `IStringLocalizer` over `.resx`.

**What would change the decision:** a translated page that misses the comparison rules, which would point first at the replacement and pluralization paths (they allocate the result string), or a gap that a real app needs and .NET cannot fill.

**Next smallest experiment:** the Inertia item after M11 lands, sharing the current locale and its lines with Vue pages in the style of `laravel-vue-i18n`.

## Review

An independent adversarial review of the uncommitted diff ([findings](../evidence/m14-review/findings.md)) found 0 critical, 0 major, 9 minor and 9 nits. It found no escaping hole and no locale leak. Every finding is fixed in the same diff, each with a test that fails without the fix. The reviewer's comparison with Laravel, Carbon and Symfony was reproducible and is kept as `conformance/m14-laravel` (decision 15). Extending it found one more difference, which is fixed too: ICU's no-break space in currency and percent output.

| Finding | Fix | Test |
|---|---|---|
| **m1** (minor) `Number.Percentage` rounded half away from zero | Rounds half to even, after dividing by 100 as Laravel does before ICU (`Number.cs`). The double is read by its shortest form in `Format` and `Currency` too. | `M1_PercentageRoundsHalfToEvenAsIcuDoes`, `ToPercent`, conformance `number#*` |
| **m2** (minor) Foreign currency symbols wrong outside English (`$ 12,50` for `US$ 12,50` in pt) | ICU's symbol per language for sixteen currencies, generated by `currency-symbols.php`; a no-break space after a letter symbol (`CHF 12.50`); ICU's U+00A0 instead of .NET's plain space | `M2_AForeignCurrencyHasIcusSymbolForTheLanguage`, `M2_TheDefaultCurrencyInPortugueseIsWrittenAsLaravelWritesIt`, conformance |
| **m3** (minor) `custom` precedence differed from `FormatsMessages` | For each key (typed, then untyped), the exact line and then the wildcard search, as `getCustomMessageFromTranslator` does (`ValidationMessages.cs`); the PHP is quoted in the code and the test | `M3_ATypedWildcardCustomMessageBeatsAnUntypedExactOne`, conformance `validation#*` (Laravel's Validator) |
| **m4** (minor) Floats printed 17 significant digits | PHP's `precision` (14) with its exponent form (`MessageSelector.PhpNumberText`), for replacements and `:count` | `M4_FloatsPrintWithPhpsFourteenSignificantDigits`, conformance `replace#*`, `choice#*` |
| **m5** (minor) LN112 for `:D` with no replacements | With no replacement, the unfilled-placeholder half of LN112 is skipped; the unused-replacement half and LN113 stay (`BladeSemanticCheck.cs`) | `M5_AColonInALineIsNotAPlaceholderWhenNoReplacementIsGiven`, `M5_WithAReplacementGiven_AnUnfilledPlaceholderIsStillLN112`; `MissingReplacementIsLN112` became `WithoutReplacements_PlaceholdersAreNotRequired` |
| **m6** (minor) A local named `lang` withheld `Render(model)` | The request-use check tracks `@foreach`/`@forelse`/`@for` variables and lambda and query parameters; a local shadows the helper, as M10's helper members allow (`BladeModels.cs`) | `M6_ATemplateLocalNamedLangShadowsTheHelper_AndRenderWithAModelStays` (5 forms), `M6_TheLangHelperOutsideALocalsScopeStillReadsTheRequest`, `M6_ALoopVariableNamedLangRendersWithoutARequest` |
| **m7** (minor) The documented raw opt-in was unsafe with a replacement | `{!! __() !!}` stays raw (parity); `__html("key", ...)` keeps the line's markup and encodes each replacement; docs say when to use which (decision 6) | `M7_*` (6 tests), the output-context matrix row `__html()` (17 places), `ApplicationCodeCannotMakeTrustedHtml` |
| **m8** (minor) Upper-case `Accept-Language` ignored | A port of Symfony's `getLanguageComponents`, `formatLocale` and `getLanguageCombinations`, applied to the supported list too (`SetLocale.cs`) | `M8_LanguageTagsAreCaseInsensitiveAsInSymfony`, `M8_LanguagesUseSymfonysForm`, conformance `preferred#*` |
| **m9** (minor) Docs and evidence the code did not back | AOT scope reworded (invariant globalization, ICU formatting not AOT-proven); the AOT log now ends with the run's `OK` line; Spanish ordinal `1.º` (and French and Dutch) fixed in code; the framework-lines claim reworded and tested line for line; every parity row marked Same now names its test | `M9_OrdinalsMatchIcu`, `FrameworkLinesAreLaravelsEnglishFilesLineForLine`, the AOT proof (`__html`, `lang.Number`, `lang.HtmlLang`) |
| **n1** LN111 missed a nested dotted key and a named `key:` | The generator indexes keys as the run time does (dotted keys only at a group's top level; empty groups missing) and reads `key:` | `N1_ADottedKeyBelowTheTopLevelCannotBeReached_SoItIsLN111`, `N1_ANamedKeyArgumentIsChecked`, `N1_AnEmptyGroupIsLN111` |
| **n2** `Has`/`Get` on an empty group | An empty group is a missing key, as `getLine` has it | `N2_AnEmptyGroupIsAMissingKey`, conformance `get#*`, `has#*` |
| **n3** `("count", null)` printed nothing | `isset` semantics: a null `count` is replaced by the number | `N3_ANullCountReplacementIsReplacedByTheNumber`, conformance `choice#1` |
| **n4** `Number.Parse` strict where ICU takes a prefix | Kept strict, listed as Differs in the parity table and in `documented-differences.json` | conformance `number#*#35-36` (documented) |
| **n5** The error page overrode the controller's locale | `ViewErrorPages` negotiates only when the request has no locale (`request.HasLocale()`) | `N5_AnErrorPageKeepsTheLocaleTheControllerChose` (HTTP, port 19148) |
| **n6** Allocations on the replacement path | Placeholders are matched in place, without building `:name` search strings; pooled storage; the result built with a pooled buffer; `:count` formatted without boxing. A line without a placeholder allocates nothing | `N6_ALineWithoutAPlaceholderAllocatesNothing_AndOneReplacementOnlyItsResult` |
| **n7** `GetGroup` handed out mutable dictionaries | The catalog stores read-only dictionaries | `N7_GroupsAreReadOnly` |
| **n8** `<html lang>` wrote `pt_BR` | `lang.HtmlLang` (`pt-BR`), used by the layout and the error page | `N8_HtmlLangIsABcp47Tag` |
| **n9** `@lang('He said "hi"')` was LN100 | The single-quoted key is read as PHP reads it and written as a C# string with escapes | `N9_ASingleQuotedKeyWithADoubleQuoteOrAnEscapeIsReadAsPhpReadsIt` |

### Verification 1

The reviewer's re-check ([findings](../evidence/m14-review/findings.md#verification-1)) passed all 18 fixes and found 2 new minors and 3 nits. All five are fixed, each with a test that fails without the fix; the two nits about Symfony and ICU are matched rather than documented. The conformance suite gained the cases that show them (726 cases, up from 649). The reviewer also showed ICU working under Native AOT, so the proof now has an ICU variant.

| Finding | Fix | Test |
|---|---|---|
| **v1** (minor) A closure tag replacement (`("b", s => ...)`) was LN112 | A tuple whose value is a lambda or an anonymous method (through a cast or parentheses) is a tag: the line must contain `<b>` and `</b>`, and the tag is not counted as a placeholder (`BladeSemanticCheck.SuppliedNames`) | `V1_AClosureTagReplacementIsNotLN112_AndRenders`, `V1_ATagReplacementWithoutItsTagInTheLineIsLN112` |
| **v2** (minor) `__html` called the missing-key handler three times | One lookup; the HTML and the text both come from its result (`Translator.GetHtmlAndText`, used by `Lang.GetHtml`) | `V2_HtmlCallsTheMissingKeyHandlerOnce`, `V2_AnEmptyJsonLineFallsBackToTheKey_EncodedInHtml` |
| **v3** (nit) Two malformed `Accept-Language` headers | Read as Symfony's `AcceptHeaderItem` reads them: `q` in any case, spaces around `=` trimmed, the value cast as PHP's `(float)` (`SetLocale.cs`) | `V3_MalformedQualitiesAreReadAsSymfonyReadsThem`, conformance `preferred#*` (5 new headers) |
| **v4** (nit) `-0%` and `-$0.00` lost their sign | A negative number that rounds to zero keeps ICU's minus sign in `Format`, `Percentage` and `Currency` (`Number.cs`) | `V4_ANegativeNumberThatRoundsToZeroKeepsItsSignAsInIcu`, conformance `number#*#51-59` in 8 locales |
| **v5** (nit) A nested `__html` value was encoded twice | A `TranslatedHtml` replacement is written as its HTML in `__html` (and as its text in `__`) | `V5_ANestedHtmlValueIsNotEncodedTwice` |
| ICU under Native AOT (suggestion) | `-p:LaraNetIcu=true` publishes the proof with `InvariantGlobalization=false` and checks the `pt` page against Laravel's recorded output; the host needs `libicu` | The ICU AOT run ([log](../evidence/m14-lang/aot-icu-publish.log)) |
