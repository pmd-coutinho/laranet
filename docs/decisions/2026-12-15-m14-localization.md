# M14 · Localization with Laravel parity

15 December 2026 · branch `pmd-coutinho/m14-lang`, from `main` at `e445008`. Not committed yet. Revised the same day after an independent review: see [Review](#review).

**Status: implemented, benchmarks pending.** Translations, pluralization, the per-request locale, build-time key checks in Blade, localized validation messages (messages only: LaraNet has no validation rule engine yet), and `Number` and date formatting are built and tested. The publishing app is translated into Portuguese (`pt`), its Blade pages and, since M11 landed, its Vue pages too: the request locale and its lines are shared with the Inertia pages, where the real `laravel-vue-i18n` renders them with the server's plural and placeholder rules ([Inertia](#inertia)). The benchmarks (a translated page against the untranslated page, and LaraNet's lookup against ASP.NET Core `IStringLocalizer` over `.resx`) run at the end, with the other benchmarks. Nothing here measures throughput; one unit test (review n6) checks that a line without a placeholder allocates nothing.

The behavior is compared with Laravel 12.x row by row in the [parity table](../parity/localization.md), and case by case with Laravel's own output: 649 cases recorded from PHP in [`conformance/m14-laravel`](../../conformance/m14-laravel/), compared by `LocalizationConformanceM14Tests` without PHP. This record covers what was built, the decisions behind it, and the evidence.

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
| Parity table | [`docs/localization/parity.md`](../parity/localization.md) |
| Runtime (`LaraNet.Core.Localization`) | `src/LaraNet.Core/Localization/`: `MessageSelector` (Laravel's selector and plural rules), `TranslationJson` (reads line files, AOT-clean), `TranslationCatalog` (immutable lines by locale, namespace and group, built once), `Translator` (`Get`, `Choice`, `GetGroup`, `Has`, the fallback, the missing-key hook, `ParseKey`, replacements), `TranslatorOptions` (`AddTranslator`, embedded and folder sources, supported locales, currency, `TimeProvider`), `Lang` (a translator bound to one locale) and `RequestLocalization` (`SetLocale`, `CurrentLocale`, `IsLocale`, `Trans`, `TransChoice` on the request), `SetLocale` middleware and `IHasLocalePreference`, `ValidationMessages` and `ILocalizedFormRequest`, `Number`, `LocalizedDate` (`TranslatedFormat`, `DiffForHumans`), `LocalizedViews` (render a view in a locale outside a request), `LocalizedValidation` (called by the generated dispatchers) |
| Framework lines | `src/LaraNet.Core/Localization/lang/en/{validation,auth,pagination,passwords}.json` (Laravel's English files, plus `validation.binding.*` for LaraNet's binding messages), `lang-laranet/{en,pt}/{dates,numbers}.json` (the `laranet::` namespace) |
| Blade | `Template`: `__`, `__html` (returns `TranslatedHtml`, a sealed `HtmlContent` with an internal constructor), `trans`, `trans_choice` and `lang`. The parser turns `@lang` and `@choice` into echoes. The emitter writes each translation echo for its HTML context. `TranslationLines.cs` reads the app's line files in the generator, with a small JSON parser that reports positions. `BladeSemanticCheck` reports LN111–LN113, and `BladeViewGenerator` reports LN114. |
| Dispatchers | `RouteDispatcherGenerator` and `.Query`: validation, required-field and binding messages go through `LocalizedValidation`, which uses the request's locale when a translator is registered and the previous English literals otherwise. |
| MSBuild | `buildTransitive/LaraNet.Core.targets`: `LaraNetLangRoot` (default `lang/`), `LaraNetFallbackLocale` (default `en`), line files as `AdditionalFiles` and as embedded resources (`laranet/lang/...`), `dotnet watch`, opt-out with `EnableLaraNetLang=false`. |
| Publishing app | `src/PoC.App/lang/` (`en` and `pt`: `messages`, `validation`, `auth`, `pagination`, `passwords`, and `pt.json`), every view translated, a language switch (`POST /locale`, `LocaleController`, `LocaleRequest`), `SetLocale` on the web group, translated form requests and controller messages, a file size and received date on the upload page. |
| Tests | `LocalizationSelectorM14Tests` (Laravel's `MessageSelectorTest` data, a golden plural index for every locale from real PHP in `Golden/plural-index.txt`), `LocalizationTranslatorM14Tests` (Laravel's `TranslationTranslatorTest` and `TranslationFileLoaderTest` ported, embedded resources, framework lines, vendor overrides, `ValidationMessages`), `LocalizationBladeM14Tests` (rendering, LN111–LN114, the dialect, MSBuild options), `LocalizationRuntimeM14Tests` (`Number`, dates, `SetLocale`, HTTP contract tests in both locales, byte-identical English, two concurrency tests), `LocalizationConformanceM14Tests` (LaraNet against the recorded PHP output, and the framework lines against Laravel's files), `LocalizationReviewM14Tests` (one test or more per review finding) |
| Laravel conformance | `conformance/m14-laravel/`: `composer.json` and `composer.lock` (illuminate/translation, validation and support v12.77.0, nesbot/carbon 3, symfony/http-foundation), `cases.json`, `laravel.php`, `currency-symbols.php`, `run-laravel.sh` (`nix shell nixpkgs#php nixpkgs#phpPackages.composer -c ./run-laravel.sh`), `recorded/laravel.json` and `recorded/currency-symbols.txt`, `documented-differences.json` (`vendor/` is ignored) |
| AOT proof | `tests/LaraNet.Views.AotProof/`: line files, a `lang` page (`@lang`, `@choice`, `__()`, `__html()`, `lang.Number`, `lang.HtmlLang`), `AddTranslator`, a `/lang` route under `SetLocale`, checks in `pt` and `en` |
| Inertia (after M11) | `src/LaraNet.Core/Inertia/InertiaTranslations.cs` (the shared lines, a once prop per locale, and `[ShareTranslations]`), `TranslationCatalog.GroupLines`; the Inertia generator writes a `TranslationKey` union and a static `TranslationGroups`; the app's `AppSharedProps` (`Locale`, `Translations`), `InertiaLocaleController` (`POST /inertia/locale`, `GET /inertia/translations/{locale}`), translated flash, error and validation messages in the Inertia controllers, `Views/inertia/app.blade.html` (`lang`, title); `resources/js/i18n/` (`laravel.ts`: the server's rules for the package; `index.ts`: the typed API and the install), every Vue page and the layout translated, with a language switch; `laravel-vue-i18n` 2.9.0 pinned in `package.json` |
| Docs | [`docs/views/blade-dialect.md`](../guide/blade-dialect.md#translations) (new "Translations" section, LN111–LN114), `src/LaraNet.Core/README.md` (new "Localization" section), [AOT publish log](../evidence/m14-lang/aot-publish.log) |

### Shared files touched

The edits to files other milestones also change are small and additive:

- `src/LaraNet.Core/LaraNet.Core.csproj` (embedded framework lines), `buildTransitive/LaraNet.Core.targets` (the lang items, after the views items), `Views/Template.cs` (five helpers), `Views/ViewEnvironment.cs` (one virtual `Lang` property), `Web/WebViews.cs` (its override), `Views/HtmlContent.cs` (`TranslatedHtml`), `Views/HtmlWriter.cs` (an internal `Encode`), `README.md`.
- `src/LaraNet.Generators/LaraNet.Generators.csproj` (links Core's English lines as resources), the Blade generator files (`BladeSyntax`, `BladeParser`, `BladeEmitter`, `BladeModels`, `BladeSemanticCheck`, `BladeViewGenerator`), `RouteDispatcherGenerator.cs` and `RouteDispatcherGenerator.Query.cs`.
- `src/PoC.Data/Contracts.cs`: an optional message delegate on the draft requests' `Validate`. Without it, the English text is unchanged.
- Tests: `BladeGeneratorHarness` (lang files), `BladeOutputContextMatrixM10Tests` (the new constructs, `__html()` included), `BladeEscapingM10Tests` (`TranslatedHtml` added to the list of trusted-HTML types), and `FormNullabilityM62Tests`, `QueryBindingM62Tests` and `QueryBindingReviewM62Tests`, which compare generated text and now expect the `LocalizedValidation` calls.
- After M11: `src/LaraNet.Generators/Inertia/InertiaPageGenerator.cs` (reads the line files for the key union), `src/LaraNet.Core/Inertia/InertiaOptions.cs` (one `JsonSerializable`), the M11 tests that list the shared props (`InertiaPagesM11Tests`, two lists) and the once-props header (`tests/browser-m11/specs/inertia.spec.ts`), `InertiaPageGeneratorM11Tests` (its in-memory run gets the app's line files, and a `string[]` `stats.published` now fails `vue-tsc`, because the page passes it to `transChoice` as the count), `InertiaSsrM11Tests` (the fake SSR server's ports and its disposal, see the checks), and the app's Vue pages, Inertia middleware, page models and controllers.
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

16. **Inertia pages get their lines from the page, as a once shared prop, not from the Vite build.** `laravel-vue-i18n` ships lines through its Vite plugin, which reads PHP files (it cannot read LaraNet's JSON groups) and bundles a file per locale. LaraNet's server already owns the locale (session, user, `Accept-Language`) and the lines (app, framework and package lines, with the fallback), so sending them with the page keeps one source of truth: the server's validation and flash messages and the client's text always agree, a line change needs no frontend build, and the lines are in the page object, so they are installed before the first render and an SSR page hydrates with no English in between. A Vite-built bundle would need the fallback merge rewritten in JavaScript, and either every locale in the first page or an asynchronous mount. Only the current locale and the groups named in `[ShareTranslations]` are sent (57 lines, about 3 KB of JSON, for the app). The once key `laranet.translations.{locale}.{version}` makes the client keep them across visits and the server skip them; a locale switch sends the new locale's once. The version is a hash of the lines (`InertiaTranslations.Version`), because the asset version (the Vite manifest's hash) does not change when only line files do: with it, a deploy that changes a line gives a new key, so an open tab is sent the new lines with its next visit, and the client and the SSR server replace the copy they hold. Sending only each page's keys would defeat that cache, so the unit is a group.
17. **The real package, with the server's two text rules installed.** The package does the loading, the reactivity, the plugin and `$t`/`$tChoice`. Its `makeReplacements` and `choose` differ from Laravel 12 on cases a page can reach (a null replacement throws, `$&` in a value is a replacement pattern, a value with a placeholder is replaced again, floats print 17 digits, `[,5]` and `pt_BR`). `patchI18n` replaces those two methods with a port of LaraNet's `Translator.Replace` and `MessageSelector`, and a test runs the package with the patch over the conformance cases against the server. The package is pinned (2.9.0) because the patch replaces methods of its class; the test fails if an upgrade changes them.
18. **Keys are typed from the fallback locale.** The generator already reads the line files for LN111, and the Inertia generator writes the page types; `[ShareTranslations("messages")]` on the shared prop makes it also write `TranslationKey`, the union of the fallback locale's keys in those groups. The pages call `trans` and `transChoice` from `resources/js/i18n`, which take a `TranslationKey`, so a missing key fails `vue-tsc`. The package's own `$t` keeps its `string` signature: Vue's `ComponentCustomProperties` cannot be narrowed by a second declaration.

## Inertia

The last M14 item, built after M11 landed:

- **Server.** `AppSharedProps` has `Locale` and `Translations` (`[ShareTranslations("messages")] InertiaProp<InertiaTranslations>`). `InertiaTranslations.Share(request, AppSharedProps.TranslationGroups)` builds a once prop for the request locale: the locale's own lines, the fallback locale's lines for the keys it lacks (so the client knows which plural rule to use), cached per catalog and locale. `GET /inertia/translations/{locale}` answers the same lines for `loadLanguageAsync`. The Vue error page negotiates the locale when the error came before `SetLocale` (a 419), as the Blade error page does. The Inertia controllers' flash, credential and upload messages now go through `request.Trans`.
- **Client.** `withApp` installs the package with the page's lines and loads them synchronously, so the first render (CSR) or hydration (SSR) is already in the page's language. On the SSR server each render has its own instance, so concurrent renders in different locales share nothing but the package's per-locale cache, which is replaced when a page brings a new version of a locale's lines. A watcher with `flush: 'sync'` applies a locale change, or a new version of the lines, when a visit's props change, before the new page renders. The layout's language switch posts the locale to `/inertia/locale` and then flushes Inertia's prefetch cache, since a page prefetched before the switch holds the old language.
- **Back and Forward.** Inertia restores a page from history with the props it had, so after a switch the earlier page's props are in the old language. Laravel has no rule for this (it never sees a history restore), and `laravel-vue-i18n` treats the language as client state that a history restore does not change. LaraNet keeps that: a restore keeps the current language, so there is no flash of the old one, and when the restored page's locale differs, the page reloads its props (`router.reload()`), so its server text (flash messages, titles, the language selector) follows. The session's language is always the one shown; Back changes the page, not the language.
- **Tests.** `InertiaTranslationsM14Tests` (9): the lines and the fallback, the app's groups and size, the once prop over HTTP (sent once, skipped while the client has it, sent again for the new locale after the switch, validation and error pages in Portuguese, the JSON endpoint, a stale version), the content version, the endpoint's supported locales, the generated key union, no page using the unchecked `$t`, `vue-tsc` failing on a key with no line, and the client against the server over 303 cases (with a negative control: without the patch the run throws). `tests/browser-m11/specs/locale.spec.ts` (5, in CSR and SSR): the switch through Inertia visits with page text, validation errors and a plural string in Portuguese and back, with no full page load; and a first visit in Portuguese whose text, recorded from the first byte of HTML through hydration, never shows English or a raw key; a page prefetched before the switch; Back after a switch; and new lines after a deploy, in an open tab and on the SSR server. With the synchronous load removed, the SSR run fails with hydration mismatches.

## Wording changes

None. Every existing English message is byte-identical. Where Laravel's wording differs, LaraNet kept its own (decision 4).

## Parity gaps

The [parity table](../parity/localization.md) lists every difference with its reason; `conformance/m14-laravel/documented-differences.json` lists the cases where LaraNet's output differs from Laravel's. The gaps that are not deliberate:

- `Number::spell` and `spellOrdinal` use ICU's spell-out rules, which .NET does not expose: LaraNet spells English only.
- `Number::ordinal` is matched for en, pt, es, fr, de, it and nl; other languages get the number.
- A foreign currency's symbol is ICU's for en, pt, es, fr, de, it and nl and sixteen currencies; another language or currency gets a common symbol or the ISO code. Symbols follow the language, not the region.
- Carbon's `diffForHumans` options `join`, `minimumUnit`, `syntax` and `aUnit` are not provided. Date lines ship for English and Portuguese only; other locales add `lang/vendor/laranet/{locale}/dates.json`.
- `translatedFormat` uses ICU's day and month names. They match Carbon in English and Portuguese (recorded cases); Carbon's own files can differ in a few abbreviations in other locales.
- In a Vue page, a whole float of 10^15 or more prints as an integer: JavaScript has one number type (two listed cases in the client test).
- `pt_BR` uses Laravel 12's English plural rule, so 0 is plural. This matches Laravel, as the golden data from PHP shows, but differs from CLDR.

Deliberate differences found by the conformance suite: a bool replacement prints `true`/`false` (decision 8); `Number.Parse` is strict where ICU returns a valid prefix; `lang.Number.ForHumans` translates its units in Portuguese.

## Checks and evidence

| Check | Result |
|---|---|
| `taskset -c 0-7,10-31 dotnet build -c Release --no-incremental` | 0 warnings, 0 errors |
| `taskset -c 0-7,10-31 dotnet test tests/LaraNet.Tests -c Release` | 2,098 passed, 0 failed, none aborted (1,417 before M14; 2,000 before the review fixes; 2,086 before Verification 1). After rebasing onto M13 (`457a2de`), `dotnet test LaraNet.PoC.sln -c Release` with `laranet-redis` running: 2,353 passed, 0 failed, none aborted; both AOT proofs re-run with the same sizes |
| Native AOT publish of `tests/LaraNet.Views.AotProof` (in `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib`) | Exit 0, 0 warnings, and the binary's run, which renders the `lang` page in `pt` and `en` and prints `OK ... under Native AOT (single native binary)`, exit 0 ([log](../evidence/m14-lang/aot-publish.log), re-run after Verification 1). |
| The same publish with `-p:LaraNetIcu=true` (`InvariantGlobalization=false`) | Exit 0, 0 warnings, and the run checks the `pt` page against Laravel's recorded output (`1.234,5`, `2%`, `-CHF 1.234,50`, `R$ 12,50`, `-0%`, `terça-feira, 15 dezembro 2026`), exit 0 ([log](../evidence/m14-lang/aot-icu-publish.log)). It needs the host's `libicu`, which the binary loads at run time (ICU 78.3 here). |
| Inertia item, after rebasing onto M11 (`cdeac1f`): `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release --no-incremental` | 0 warnings, 0 errors |
| Inertia item: `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release` | 2,512 passed, 0 failed, none aborted after the review fixes (2,509 before them; the 9 in `InertiaTranslationsM14Tests` included). The first runs failed 3 tests on ports, none in the new code. M14's `LocalizationRuntimeM14Tests` and M11's Inertia tests both bound 19140–19143, because the two milestones were written on separate branches; the M14 tests now use 19171–19178. M11's SSR tests and M13's `BrowserContractM13Tests` both used 19131 and 19132; the SSR fakes now use 19133 and 19135. M11's `FakeSsrServer` called `Stop()` then `Close()`, and the second call bound the port again while removing it ("address already in use"); it now calls `Close()` alone |
| Inertia item: the client against the server (`TheClientsTransAndTransChoice_MatchTheServer_...`) | 303 cases (the conformance select and replace cases, the app's `messages` lines in `en` and `pt`, fallback-locale plurals) give the same text. The 2 cases with numbers of 1e15 and above are listed and asserted to differ. With the patch turned off the test fails: the stock package throws on a `null` replacement and differs on 7 of the 40 select and replace cases |
| Inertia item: `scripts/run-m11-browser.sh` (Playwright, CSR then SSR) | CSR 14 passed, SSR 14 passed, exit 0, including the 5 `locale.spec.ts` tests (11 and 2 before the review fixes). With the i1, i2 and i3 fixes taken out, their three tests fail in both modes. Negative control: with the client's synchronous `loadLanguage` removed, SSR fails with hydration mismatches, the English flash the test watches for (CSR still passes, because the asynchronous load finishes before mount) |
| Inertia item: `InertiaDifferentialM11Tests` | 5 passed |
| Inertia item: Native AOT proofs, re-run | `LaraNet.Views.AotProof` (13,071,424 bytes) and its ICU variant (13,248,592 bytes): exit 0, 0 warnings, same sizes as before. `LaraNet.Inertia.AotProof` (13,956,784 bytes, 13,763,472 before it shared the lines): exit 0, 0 warnings, prints `OK`. Since review finding i4 it shares a `[ShareTranslations]` prop and checks the en and pt lines, the versioned once key, the skip and the endpoint's JSON under Native AOT |
| `git diff --check` (untracked files included through `git add -N`) | Clean |

The AOT proof's binary is 13,071,424 bytes with invariant globalization (13,026,144 before Verification 1, 12,943,376 before the review fixes) and 13,248,592 bytes with ICU; M10's was 9,165,664. The growth comes from the proof now registering the translator and `SetLocale` and rendering `@lang`, `@choice`, `__()`, `__html()`, `lang.Number` and `lang.Date`. The default variant sets `InvariantGlobalization`, so it formats with the invariant culture in both locales and proves the translator, the embedded lines and the helpers AOT-clean. The ICU variant (`-p:LaraNetIcu=true`) proves ICU's locale formatting under Native AOT too, with one requirement: the host must have `libicu` installed, because .NET loads it at run time and does not link it into the binary. An app that cannot rely on it keeps `InvariantGlobalization` and gets invariant formatting in every locale.

The PHP golden data was produced under PHP in a temporary `nix shell nixpkgs#php` (PHP 8.5.13, ICU 73.2): the plural indexes for every locale (`Golden/plural-index.txt`), and the conformance cases (`conformance/m14-laravel/recorded/laravel.json`), which `run-laravel.sh` regenerates. No service containers were created; `laranet-pg` was used as is by the existing database tests.

## Decision

Implemented. Keep or revise after the benchmarks:

- a translated page against the same page untranslated, under the [comparison rules](../../ROADMAP.md#comparison-rules);
- LaraNet's lookup against ASP.NET Core `IStringLocalizer` over `.resx`.

**What would change the decision:** a translated page that misses the comparison rules, which would point first at the replacement and pluralization paths (they allocate the result string), or a gap that a real app needs and .NET cannot fill.

**Next smallest experiment:** the two benchmarks above, run with the others at the end. The Inertia item is built ([Inertia](#inertia)); a page with many keys could later share a second, smaller group per section if 3 KB per locale grows.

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

### Inertia sharing review

The review of the Inertia item ([findings](../evidence/m14-review/findings.md#inertia-sharing-review)) passed it with 2 minors and 4 nits. All six are fixed, each with a test that fails without the fix (browser tests for the client-side ones, run with the fixes taken out: the three fail in CSR and SSR).

| Finding | Fix | Test |
|---|---|---|
| **i1** (minor) A link prefetched before a switch showed the old language | `switchLocale` flushes the prefetch cache when the switch succeeds (`router.flushAll()`) | `locale.spec.ts` "a page prefetched before the switch is shown in the new language" (CSR, SSR) |
| **i2** (minor) No content version: an open tab and the SSR server kept stale lines after a lang-only deploy | `InertiaTranslations.Version`, a SHA-256 of the locale, the fallback locale and every line (16 hex digits), in the once key `laranet.translations.{locale}.{version}` and the prop; the client keys its lines by it and drops the package's static `I18n.loaded` entry for a new version, in the browser and on the SSR server | `TheVersionIsAHashOfTheLines_SoAChangedLineGivesANewOnceKey`, the stale-key visit in `TheLinesAreSentOncePerLocale_...`, `locale.spec.ts` "new lines after a deploy replace the old ones in an open tab and on the SSR server" (the SSR half posts two versions of a page to the SSR server's `/render`) |
| **i3** (nit) Back after a switch showed the earlier page in the old language | A history restore keeps the current language and reloads the page's props when its locale differs; the selector follows the page's locale (decision recorded under Inertia, above) | `locale.spec.ts` "Back after a switch shows the earlier page in the current language": no English text from Back on, `lang="pt"`, the selector and the title in Portuguese |
| **i4** (nit) The Inertia AOT proof did not run `InertiaTranslations` | The proof shares a `[ShareTranslations]` prop: the en and pt lines with the fallback, the versioned once key, the skip, and the endpoint's JSON | `LaraNet.Inertia.AotProof` under Native AOT |
| **i5** (nit) The comment said `$t`/`$tChoice` keys were typed | Partly a misreading: `laravel-vue-i18n`'s `index.d.ts` does declare both in `ComponentCustomProperties`, with a `string` key, and a second declaration cannot narrow them (`TS2717`). The comment now says so and names the typed functions | `ThePagesUseTheTypedFunctions_NotThePackagesUncheckedGlobals` (no page calls the unchecked `$t`) |
| **i6** (nit) The translations endpoint accepted any locale with lines | It accepts `SetLocale.SupportedLocales` (`TranslatorOptions.SupportedLocales`, by default the locales with lines) | `TheTranslationsEndpoint_ServesOnlyTheSupportedLocales` |

## 2026-12-16 · Benchmarks (macOS)

Evidence: [`docs/evidence/m14-bench/macos/`](../evidence/m14-bench/macos/README.md). Run on an Apple M1 Pro (8P+2E cores,
16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16, Release, Server GC hosts), with native Homebrew PostgreSQL
17.12 ([setup](../evidence/backlog-macos/environment.md)). Not comparable in absolute terms with the Linux results
for M9–M11; only the paired ratios are. macOS cannot pin threads; the runs were unpinned, as the only busy processes.

**Setup.** The M10 Blade pages of `2de32b6` (M14, translated) against `457a2de` (M13, untranslated), 3 interleaved
runs, 32 workers, cookie sessions, the cache store `null` on both (the runner reseeds between scenarios). The lookup
benchmark: LaraNet's `Translator` against `IStringLocalizer` over `.resx`, in `en` and `pt`.

| Check | Result |
|---|---|
| Throughput, translated/untranslated | 95.2–99.9% on all 8 pages |
| P99 | 0.971–1.049× except the encoding-heavy 100-post list, **1.159×** |
| Allocation | +227 to +552 B on forms and the home page; **+10.3 KB (100 posts) and +22.4 KB (encoding-heavy)** on the lists |
| Lookup vs `.resx` | plain line 0.45–0.56× (0 B); two placeholders 1.42–1.46×; plural 3.70–4.08× (about 930 B) |

**Misses and likely causes.**
- The 100-post lists allocate about 100 B more per row, and the encoding-heavy list's P99 is 1.16×. Each row now goes
  through `@lang('messages.posts.by', ...)`: the placeholder tuples, the replaced line and the escaped values are new
  strings per row, where the untranslated view wrote the fields to the output. Substituting placeholders straight
  into the view's buffer would remove them.
- `trans_choice` parses the plural line (`MessageSelector`) on every call. Caching the parsed segments per line would
  remove most of the 4×.

**Verdict: revise.** A translated page meets the throughput rule on every page, but the long lists miss the P99 rule
on encoded content and the allocation threshold, because of per-row placeholder substitution.
