# M14 localization: independent adversarial review

This review covers the uncommitted M14 diff in the `m14-lang` worktree, based on `main` at `e445008`. The scope is the source, the generator, the `lang/` files, the tests and the docs. No source, test or doc file was edited. All probes ran outside the repository, in a scratch directory.

**Totals: 0 critical, 0 major, 9 minor, 9 nits.**

I found no escaping hole in the new constructs, and no locale leak between requests. Every finding is a parity gap, a generator false positive or negative, or a doc claim that the code does not back up.

## Method

- **Build and tests.** `taskset -c 0-7,10-31 dotnet test LaraNet.PoC/LaraNet.PoC.sln -c Release` gave 2,000 passed, 0 failed, 0 skipped, and no "aborted" in the log. The decision record says 1,417 tests before M14 and 2,000 after.
- **Laravel reference.** I compared outputs against Laravel's own code, not against memory:
  - `composer require illuminate/translation:^12 illuminate/validation:^12 illuminate/support:^12 nesbot/carbon:^3` in a scratch folder, under `nix shell nixpkgs#php` (PHP 8.5.13, intl with ICU 73.2). That installed `illuminate/*` v12.77.0, plus `symfony/http-foundation` as a dependency.
  - A single `cases.json` was fed both to a PHP script that calls Laravel and to a C# console app that references the worktree's Release `LaraNet.Core.dll`. The two outputs were diffed line by line: 412 lines covering `MessageSelector::choose`, `makeReplacements`, `Number::*` in en, pt, pt_BR, es, de and fr, and Carbon's `diffForHumans` and `translatedFormat` in en and pt.
- **Generator.** I built a scratch project that imports `LaraNet.Core.props`/`.targets` and uses the generator as an analyzer, with its own `lang/` and `Views/`. A second scratch app drove `CSharpGeneratorDriver` directly to test incremental runs.
- **Escaping.** I rendered a view with `@lang`/`@choice`/`__()` in a script, an attribute, a comment, a textarea and `{!! !!}`, with an XSS payload as the replacement value.
- **Concurrency and allocations.** An in-process probe (see "Checked and sound").
- **AOT.** I re-ran the Native AOT publish of `tests/LaraNet.Views.AotProof` and ran the binary.

---

## Minor

### m1. `Number.Percentage` rounds half away from zero, not half to even as ICU does

- **Where:** `src/LaraNet.Core/Localization/Number.cs:80`.
- **Reproduction:** `Number.Percentage(2.5)`, `Number.Percentage(0.125, 0, maxPrecision: 2)` and `Number.Percentage(12.345, 2)` in every locale.

| Call | Laravel (`Number::percentage`, ICU) | LaraNet |
|---|---|---|
| `percentage(2.5)` | `2%` | `3%` |
| `percentage(0.125, maxPrecision: 2)` | `0.12%` | `0.13%` |
| `percentage(12.345, 2)` | `12.34%` | `12.35%` |

The same difference appears in pt (`0,12%` against `0,13%`), es, de and fr.

- **Cause:** `Format` goes through `TryDecimal` and `HalfEven`, but `Percentage` formats the raw `double`. .NET's custom numeric format rounds a midpoint away from zero. Laravel's code is `$formatter = new NumberFormatter($locale ?? static::$locale, NumberFormatter::PERCENT); ... return $formatter->format($number / 100);`, and ICU's default rounding mode is half-even.
- **Docs that are wrong:**
  - `parity.md:95` says "Same (`ToPercent`)". The test has no midpoint case.
  - Decision 9 says "Rounding is half to even, as ICU does".
- **Fix:** convert to `decimal` and call `HalfEven(value, maxPrecision ?? precision)` before formatting, as `Format(double)` does. Add the three rows above to `ToPercent`.
- **Verdict:** CONFIRMED (PHP and C# outputs diffed).

### m2. A foreign currency's symbol is wrong outside English, including the app's default currency in `pt`

- **Where:** `Number.cs:140-163` (`CurrencySymbol`).
- **Reproduction:** `new Lang(t, "pt", opts).Number.Currency(12.5)` uses the default `TranslatorOptions.Currency = "USD"`.

| Locale and currency | Laravel (`Number::currency`) | LaraNet |
|---|---|---|
| pt, USD | `US$ 12,50` | `$ 12,50` |
| pt, `-3.5` USD | `-US$ 3,50` | `-$ 3,50` |
| pt, JPY | `JP¥ 1.234` | `¥ 1.234` |
| es, USD | `12,50 US$` | `12,50 $` |
| es, GBP | `12,50 GBP` | `12,50 £` |
| es, BRL | `12,50 BRL` | `12,50 R$` |
| es, JPY | `1.234 JPY` | `1.234 ¥` |
| fr, GBP | `12,50 £GB` | `12,50 £` |
| en, CHF | `CHF 12.50` (with a space) | `CHF12.50` |

en, de and pt with BRL, EUR and GBP match.

- **Docs that are wrong:** `parity.md:96` says "Same ... for `$`, `€`, `£`" and names only the French `$US` as a gap. In fact a fixed table maps a foreign currency to one symbol for every locale. In `pt`, every amount in the default currency differs.
- **Fix:**
  - The honest fix is documentation: write in the parity row that a foreign currency's symbol is the fixed table's for every locale, with the pt and es examples.
  - Optionally, add a small per-language table for the common cases (pt and es: `US$`, `JP¥`; es: ISO codes for non-euro currencies).
  - For a currency whose symbol is a code, insert a space as ICU does (`CHF 12.50`).
- **Verdict:** CONFIRMED.

### m3. The precedence of `validation.custom` differs from `FormatsMessages` for size rules

- **Where:** `src/LaraNet.Core/Localization/ValidationMessages.cs:119-145` (`Custom`).
- **Reproduction:** `validation.json` contains this `custom` section:

  ```json
  "custom": { "email": { "max": "E-mail too long (untyped exact)" },
              "*":     { "max": { "string": "Any string too long (typed wildcard)" } } }
  ```

  The C# call is `new ValidationMessages(t, "en").Get("max", "email", ("max", 3))`. The Laravel call is `Validator::make(['email' => 'abcdef'], ['email' => 'max:3'])`.
- **Actual:** `E-mail too long (untyped exact)`.
- **Expected (Laravel 12):** `Any string too long (typed wildcard)`. `getCustomMessageFromTranslator` walks its keys in order. For each key it tries the exact line and then the wildcard search before it moves to the next key:

  ```php
  foreach (Arr::wrap($keys) as $key) {          // [custom.email.max.string, custom.email.max]
      if (($message = $this->translator->get($key)) !== $key) return $message;
      $message = $this->getWildcardCustomMessages(Arr::dot((array) $this->translator->get('validation.custom')), $shortKey, $key);
      if ($message !== $key) return $message;
  }
  ```

  LaraNet tries the typed exact key, then the untyped exact key, then the untyped wildcard, and only then the typed wildcard.
- **Docs that are wrong:** `parity.md:80` says "the same order. Same".
- **Fix:** loop over `[typedKey, key]`. For each one, try the exact line and then the `Dot`/`StrIs` search, which is the order Laravel uses. Add this case to `CustomMessagesWinAndWildcardsMatch`.
- **Verdict:** CONFIRMED (Laravel's Validator and LaraNet run on the same lines).

### m4. Float replacements and `:count` print 17 significant digits; PHP prints 14

- **Where:** `Translator.cs:392` (`case double d: return MessageSelector.PhpNumberText(d)`) and `MessageSelector.cs:109`.
- **Reproduction:**
  - `t.Choice("messages.apples", 1.1 + 2.2)` with `"{0} none|[1,*] :count apples"`.
  - `t.MakeReplacements(":g", [("g", 0.30000000000000004)])`.
- **Actual:** `3.3000000000000003 apples` and `0.30000000000000004`.
- **Expected (Laravel):** `3.3 apples` and `0.3`. PHP's string cast of a float uses `precision` (14), not `serialize_precision`.
- **Docs that are wrong:** `parity.md:39` says "The shortest round-trip text, as PHP prints it". PHP does not print that.
- **Fix:** in `PhpNumberText`, format with `"G14"`, then switch to PHP's exponent form below `1e-4` and at or above `1e15`. The `"R"` form is right only for `var_export` and `json_encode`.
- **Verdict:** CONFIRMED.

### m5. LN112 false positive for a colon that is not a placeholder

- **Where:** `src/LaraNet.Generators/Views/TranslationLines.cs:238` (the `Placeholders` regex) and `BladeSemanticCheck.cs:294`.
- **Reproduction:** `lang/en/messages.json` contains `{"thanks": "Thanks :D"}`, and the view contains `<p>@lang('messages.thanks')</p>`.
- **Actual:** the build fails:

  ```text
  t1.blade.html(1,10): error LN112: The 'en' line of 'messages.thanks' has the placeholder :D, which no replacement fills. Pass ("d", value): "Thanks :D"
  ```

- **Expected:** no error. With no replacements, Laravel prints `Thanks :D`, and so does LaraNet at run time.
- **Cause:** `SuppliedNames` returns an empty list, not null, when there are no replacements. Every `:word` in the line then counts as required. Text such as `:D`, `:P`, `:root` or `:hover` in a help line therefore breaks the build. The only ways out are to pass a dummy replacement or to silence LN112 for the whole project.
- **Fix:** with zero replacements, skip the "unfilled placeholder" half of LN112, and keep LN113's comparison between locales. Alternatively, make the unfilled half a warning. Keep the "replacement the line does not use" half as an error.
- **Verdict:** CONFIRMED (scratch build).

### m6. A template identifier named `lang` now marks the view as reading the request, which breaks `Render(model)`

- **Where:** `src/LaraNet.Generators/Views/BladeModels.cs:330`.
- **Reproduction:** `Views/t3.blade.html` contains:

  ```text
  @model(string[])
  @foreach (var lang in Model)<p>{{ lang }}</p>@endforeach
  ```

  C# code calls `Views_T3.Render(new[] { "en" })`.
- **Actual:** `error CS0619: 'Views_T3.Render(string[], int)' is obsolete: 'The view 't3' reads the request (... lang) ...'`. Before M14 this view compiled and rendered without a request.
- **Expected:** a loop variable or local named `lang` (a natural name in a language picker) is not the `lang` helper. The error also lands on the caller's C#, not on the template.
- **Cause:** any `lang` identifier token not preceded by `.`, `->` or `?` counts as use of the helper.
- **Fix:** bind it. The semantic check already has a `SemanticModel`, so test that the symbol is `Template.lang`. At minimum, skip a token that is a declaration (`var lang`, a `foreach` variable or a lambda parameter). The decision record already accepts that a local delegate named like a helper forces `Render(request, …)`. A plain variable named `lang` is a new, wider case and should be listed there if it stays.
- **Verdict:** CONFIRMED (scratch build).

### m7. The documented raw opt-in is unsafe as soon as a replacement is added

- **Where:**
  - `docs/views/blade-dialect.md:375` and `docs/localization/parity.md:71`: "a line with trusted markup is written `{!! __("messages.intro") !!}`".
  - Code: `Translator.Replace`, which does not encode values.
- **Reproduction:** `@model(string)` with `{!! __("messages.hello", ("name", Model)) !!}`, where `hello` is `"Hello :name"`. Rendered with `Model = "</script><img src=x onerror=alert(1)>"`, the output is `Olá </script><img src=x onerror=alert(1)>"'`, and the build gives no diagnostic.
- **Judgment on encoding `@lang`:** the choice is sound and safer than Laravel. Laravel's `@lang('k', ['name' => $input])` compiles to `<?php echo app('translator')->get(...) ?>`, which is XSS whenever a replacement holds input. In LaraNet's renders, `@lang`/`@choice`/`__()` were encoded in a script, a quoted attribute, a comment and a textarea, and LN109 refused an unquoted attribute value and the position between attributes.
- **Gap:** no safe raw opt-in exists. The only escape hatch for a line with markup is `{!! !!}`, which also emits the replacements raw. Laravel has the same hazard, but LaraNet's docs present this form as the recommended path without a warning.
- **Fix:**
  - Document that `{!! __(…) !!}` must never take a replacement that holds user input.
  - Better: add a helper that returns HTML from a line with trusted markup and encodes each replacement value before substitution, for example `__html("key", ("name", v))` returning an `HtmlString`.
  - Optionally, warn when `{!! !!}` wraps `__`/`trans`/`trans_choice` with any replacement argument.
- **Verdict:** CONFIRMED.

### m8. `Accept-Language` with an upper-case language is ignored

- **Where:** `src/LaraNet.Core/Localization/SetLocale.cs:144-147` (`FormatLanguage` returns a tag without `-` unchanged).
- **Reproduction:** `SetLocale.PreferredLanguage("PT", ["en", "pt", "zh_Hant"])` and the same call with `"ZH"`.
- **Actual:** null for both, so the app's default locale applies.
- **Expected (Symfony `Request::getPreferredLanguage`, run in PHP):** `pt` and `zh_Hant`. Symfony's `getLanguageComponents` lower-cases the whole tag first: `str_replace('_', '-', strtolower($locale))`. It then gives the script title case and the region upper case. Language tags are case-insensitive under BCP 47.
- **Also:** `zh-Hant-TW` becomes `zh_HANT_TW`, not Symfony's `zh_Hant_TW`. It still reaches `zh_Hant` only through the shorter `zh` combination. The doc comment at `SetLocale.cs:214` claims the Symfony form.
- **Fix:**
  - Port `getLanguageComponents`: lower-case the language, title-case a four-letter script, upper-case a two-letter region.
  - Apply the same formatting to the supported list, as Symfony's `array_map($this->formatLocale(...), $locales)` does.
- **Verdict:** CONFIRMED.

### m9. Docs and evidence that do not match the code

1. **AOT proof scope.** Decision record line 99 says the binary grew because "the proof now using the translator, `Number`, the dates and `SetLocale`". The proof page (`tests/LaraNet.Views.AotProof/Views/pages/lang.blade.html`) uses only `@lang`, `@choice` and `__()`. The project sets `InvariantGlobalization=true`, so no ICU number or date formatting runs under AOT. The pt `Number`/date output of the app is therefore not AOT-proven. **Fix:** reword the sentence. Optionally, add a `lang.Number.Format` and `lang.Date(...).TranslatedFormat` line to the proof page, and accept English separators under invariant globalization.
2. **The AOT evidence log stops at "Generating native code".** It does not contain the run's `OK ... Native AOT` line that the decision record cites. I re-ran the proof: exit 0, 0 warnings, a 12,943,376-byte binary, and the binary prints `OK: ... and @lang/@choice/__() in pt and en from embedded JSON lines, under Native AOT (single native binary)`. The claim is true, but the log does not show it. **Fix:** append the run output to `docs/evidence/m14-lang/aot-publish.log`.
3. **Ordinals.** `parity.md:99` lists "`º` for Portuguese, Spanish, Italian and Galician". ICU writes `1.º` for Spanish, and LaraNet writes `1º` (`Number.cs:237`). **Fix:** use `".º"` for `es`, or drop Spanish from the sentence.
4. **"Laravel's English rule lines: Byte-identical".** `parity.md:83` is true line by line. I compared with PHP: `auth`, `pagination` and `passwords` are identical, and `validation` equals Laravel's file plus LaraNet's `binding` section. However, the cited test `FrameworkLinesAreLaravelsEnglishFiles` checks four lines, not the files. **Fix:** say "identical apart from the added `binding` section", and make the test compare every line against a golden file generated from PHP, as `plural-index.txt` is.

**Verdict:** CONFIRMED.

---

## Nits

### n1. LN111 false negative for a dotted key inside a nested object, and for a named argument

- **Where:** `TranslationLines.cs:70-94` and `BladeSemanticCheck.cs:265`.
- **Reproduction:**
  - `{"a": {"b.c": "x"}}` with `{{ __("messages.a.b.c") }}` builds clean. At run time it prints `messages.a.b.c`, because `Arr::get` reads only an exact dotted key at the top level, and the run-time `Flatten` mirrors that.
  - `{{ __(key: "messages.missing_named") }}` also builds clean.
- **Fix:**
  - In the generator's `Flatten`, skip dotted keys below the top level, as the run time does.
  - Accept a named `key:` argument.
- **Verdict:** CONFIRMED.

### n2. `Has` and `Get` on an empty group differ from Laravel

- **Where:** `Translator.cs:133` and `:211`.
- **Reproduction:** `{"empty": {}}`. LaraNet's `t.Has("messages.empty")` is `True`. Laravel's is `false`, because `getLine` returns a group only `if (is_array($line) && count($line) > 0)`, so the lookup falls through to the missing-key path. LaraNet also skips the missing-key handler for this case.
- **Fix:** treat an empty dictionary as missing.
- **Verdict:** CONFIRMED.

### n3. `("count", null)` replaces `:count` with an empty string

- **Where:** `Translator.cs:253`.
- **Reproduction:** `t.Choice("messages.apples", 3L, ("count", null))` gives ` apples`. Laravel gives `3 apples`, because it tests `! isset($replace['count'])` and `isset` is false for null.
- **Fix:** `if (name == "count" && value is not null)`.
- **Verdict:** CONFIRMED.

### n4. `Number.Parse` is strict; ICU accepts a valid prefix

- **Where:** `Number.cs:66`.
- **Reproduction:**

| Call | Laravel | LaraNet |
|---|---|---|
| `Number::parse("1.234,5")`, en | `1.234` | `null` |
| `Number::parse("1,234.5")`, pt | `1.234` | `null` |

- **Assessment:** arguably LaraNet's answer is better.
- **Fix:** list it as "Differs" in `parity.md`.
- **Verdict:** CONFIRMED.

### n5. The error page overrides a locale the app set itself

- **Where:** `src/PoC.App/App/Http/Views/ViewModels.cs:25`.
- **Reproduction:** a controller calls `request.SetLocale("pt")` and then returns `Response.Error(..., 409)`. `ViewErrorPages.Render` calls `request.SetLocale(locale.Resolve(request))` unconditionally, so the page follows the session or header instead.
- **Fix:** resolve only when the request has no `LaraNet.Locale` item yet.
- **Verdict:** CONFIRMED by reading.

### n6. Allocations on the replacement and choice paths

These numbers are not a benchmark. The probe rendered generated views with `LocalizedViews.Render` into a reused buffer, 10,000 times each, and measured `GC.GetAllocatedBytesForCurrentThread`.

| Render or call | Bytes |
|---|---|
| `@lang('messages.plain')` | 176 B per render, the same as the literal `<p>Plain text</p>`. A translated line without replacements adds nothing. |
| `@lang('messages.hello', ("name", Model))` | 672 B per render, against 176 B for `Hello {{ Model }}` |
| `Lang.Get` with one replacement | 496 B |
| `Lang.Choice` with no replacements | 472 B: the `withCount` array, the boxed `long`, the search strings and the `StringBuilder` |

- **Cause:** `Replace` builds `":" + name` and the upper-cased and first-letter-capitalized forms on every call.
- **Fix, for the pending benchmark:** precompute the search texts per call site, or scan for `:` and compare in place; format `count` without boxing.
- **Verdict:** CONFIRMED (measured).

### n7. `GetGroup` and `TryGetGroupValue` hand out the catalog's own mutable dictionaries

- **Where:** `Translator.cs:189`.
- **Reproduction:** `((Dictionary<string, object>)t.GetGroup("validation")!)["required"] = "x"` changes the line for every later request. "Immutable after startup" is a convention, not enforced.
- **Fix:** store `FrozenDictionary`, or wrap the dictionaries in `ReadOnlyDictionary` at `Build()`.
- **Verdict:** CONFIRMED by reading.

### n8. `<html lang="{{ lang.Locale }}">` writes `pt_BR` for a region locale

- **Where:** `layouts/app.blade.html` and `errors/error.blade.html`, and the dialect doc's example.
- **Detail:** Laravel's skeleton writes `str_replace('_', '-', app()->getLocale())`. The output is encoded, so there is no injection. For the app's `en`/`pt` the result is right; for a region locale it is an invalid BCP 47 tag.
- **Fix:** add `lang.HtmlLang` (underscore to hyphen), or show the `Replace` in the doc example.
- **Verdict:** CONFIRMED by reading.

### n9. `@lang` with a single-quoted key that contains `"` or `\` is LN100

- **Where:** `BladeParser.cs`, `DoubleQuoteFirstArgument`.
- **Reproduction:** `@lang('He said "hi"')` gives `error LN100: ... Too many characters in character literal`. Blade accepts it.
- **Assessment:** the hint is clear, and `{{ __("He said \"hi\"") }}` works. However, the docs say "Blade's single-quoted key is accepted" without the restriction.
- **Fix:** state the restriction in the docs, or escape the quote when converting.
- **Verdict:** CONFIRMED.

---

## Checked and found sound

### Escaping

- `@lang`/`@choice` become `EchoNode`s with the same context as `{{ }}`. A quoted attribute value uses `WriteAttributeValue`; text, script and comment use `Write`. An unquoted attribute value or the position between attributes is LN109.
- With the XSS payload above as a replacement, the output was encoded in `<script>`, `title='...'`, `<!-- -->` and `<textarea>`.
- The M10 matrix has rows for `@lang`, `@choice` and `__()`. `trans()` and `trans_choice()` share the `{{ }}` path.
- Flash and status messages that carry a post title (`messages.status.published`) are rendered through `{{ message }}` in `components/flash`.
- Validation messages hold no user input: there is no `:input`, and attribute names come from `attributes`. They reach the page through `{{ }}` or the JSON encoder.

### Locale values

- `Accept-Language`, the session value and `IHasLocalePreference` are matched against the supported list before use.
- No locale reaches a file path at run time: the catalog is built at startup.
- No cache key or cookie holds a locale; only the session value does.
- `request.SetLocale` rejects `/`, `\`, `..` and NUL, as Laravel's `setLocale` does.

### Per-request state

- The locale is a request item.
- `WebViewEnvironment` is created per render, so its cached `Lang` cannot leak.
- The only static state is `FrameworkLines.Default` (a lazy, read-only translator) and the `[ThreadStatic]` re-entry flag of the missing-key handler. The handler is synchronous and the flag is reset in `finally`.
- The middleware order is right: `RenderWebErrors`, then `StartSession`, `VerifyCsrfToken`, `AuthenticateSession`, then `SetLocale`. The session and the user exist when `SetLocale` runs.
- **Concurrency probe:** 20,000 renders on 32 threads, alternating pt and en, with 200 missing-key lookups hitting a handler that sleeps 1 ms. Result: 0 wrong-locale outputs, 0 wrong keys, 200 handler calls, as expected.

### MessageSelector

All 28 PHP-diffed cases are identical, including these:

- `{0}`, `[a,b]`, `[*,b]`, `[a,*]`, and an empty bound `[,5]` compared as strings;
- `Inf` (not a condition);
- surrounding whitespace, segments that keep their untrimmed text, a newline in a value, and a fraction in a range;
- the ru, pl, ar and fr rules;
- `pt-BR` with a hyphen, which has no rule (as in Laravel).

The plural-index golden file was generated from PHP and matches the code.

### Replacements

These are identical to PHP's `strtr`:

- longest search first;
- no re-replacement (`:x::x` with `x = ":x"`);
- `:Name` given separately overriding `:name`'s capitalized form;
- `ucfirst` and upper-casing of `élan`.

The `ß` upper-case (`SS` in PHP, `ß` in .NET) is too marginal to report.

### Lookup order

- The JSON line comes first, for the requested locale only. Laravel does not fall back for sentence keys, as I checked in Laravel 12.77's `Translator::get`.
- Then the group line in the locale, then in the fallback, then the key.
- `""` and `"0"` JSON lines give the key.
- `has` and `hasForLocale` turn the handler off.
- `localeForChoice` and `determineLocalesUsing` match Laravel.
- Laravel has no `pt_BR` → `pt` region fallback, and LaraNet does not invent one.

### Formatting

- `Number::format`, `fileSize`, `forHumans`/`abbreviate` in English, `ordinal` and `spell`/`spellOrdinal` in English, and `currency` for a locale's own currency are identical to PHP. The pt units of `forHumans`/`abbreviate` are a documented extension.
- **Carbon:** all 154 `diffForHumans` and `translatedFormat` outputs are identical in en and pt. The probe used Carbon 3 against a fixed now, with these settings:
  - `diffForHumans` default, `short` and `parts: 2`, against another date;
  - `translatedFormat` with `l, j F Y`, `D, d M y`, `jS F`, `g:i a A`, `N w z W t L o`, `c` and `r`.

### Validation

- With no translator, the English messages are byte-identical to before M14.
- `LocalizedValidation.TryGetQuery`/`TryGetForm`/`ValidateAndMerge`/`Validate` match the `QueryBinding`/`FormBinding`/`FormRequest` code they replace, path for path: the same 422 body through `Response.ValidationFailed`, and the same first-error-wins rule.
- A valid request does no lookup unless its form is `ILocalizedFormRequest`.
- The changed M6.2 generated-text assertions (`FormNullabilityM62Tests`, `QueryBindingM62Tests`, `QueryBindingReviewM62Tests`) are justified. They follow the new call targets one for one, with the same arguments plus `request`. No assertion was dropped or weakened.
- The `pt` files of the publishing app cover every key of the `en` files, and every key that C# passes to `Trans` or `ValidationMessages.Get`.

### Generator incremental behavior

I tested this with `CSharpGeneratorDriver`, keeping the same compilation and changing only additional texts:

- adding the missing key to `en/messages.json` clears LN111 with no C# change;
- adding `pt/messages.json` raises LN113;
- breaking the JSON gives LN114 at the position.

The M10 diagnostics and matrix still hold: the full suite passes.

### AOT

- I re-ran the publish: exit 0, 0 warnings with `TreatWarningsAsErrors`, and the binary is 12,943,376 bytes, as recorded. It prints the Native AOT `OK` line.
- The catalog uses `Utf8JsonReader` with no serializer and no reflection.
- `Assembly.GetManifestResourceNames` is AOT-safe.
- `Stringable<T>` captures `typeof(T)` without reflection.
- The ILC trim analysis reported nothing.

## Probes

The probes are in the reviewer's scratch directory, which a cleanup can remove. The essential inputs and outputs are quoted above.

- `probes/cases.json`, `probes/laravel.php`, `cs/Program.cs`: the PHP and C# diff.
- `probes/val.php`, `cs2/`: validation precedence, float `:count`, `("count", null)` and the empty group.
- `probes/sym.php`: Symfony `getPreferredLanguage`.
- `gen/`: generator scratch builds for LN112, LN111, the `lang` identifier and the raw opt-in render; the allocation probe; the concurrency probe.
- `inc/`: the incremental driver.

## Verification 1

**Verdict: PASS.**

All 18 findings are fixed. I reproduced each one again myself; I did not rely only on the implementer's tests. Nothing new is critical or major. Two new minor findings and three nits are listed below.

### Suite and AOT

- **Tests:** `taskset -c 0-7,10-31 dotnet test LaraNet.PoC/LaraNet.PoC.sln -c Release` passed 2,086 of 2,086, with 0 failed, 0 skipped, no "aborted" and 0 build warnings. I ran it twice; the second run had no other build running at the same time.
- **AOT proof:** the Native AOT publish of `tests/LaraNet.Views.AotProof` exits 0 with 0 warnings. The binary is 13,026,144 bytes, as recorded. It prints `OK: ... @lang/@choice/__()/__html() in pt and en ... under Native AOT (single native binary)`. The evidence log now contains this run line.

### Conformance data

- **Regeneration.** I copied `conformance/m14-laravel` to a scratch folder without `vendor/`. There I ran `composer install` from the committed lock and then `run-laravel.sh` (PHP 8.5.13, ICU 73.2). The run reported 649 cases. Both regenerated files are byte-identical to the committed ones: `recorded/laravel.json` and `recorded/currency-symbols.txt`.
- **My original data.** My first-review PHP outputs (412 cases) are a subset of the recorded cases, with 0 values different.
- **`documented-differences.json`** has four entries. Each one is a real, justified difference:
  - `replace#4`: booleans print `true`/`false` (decision 8).
  - `Number::parse`: ICU returns a lenient prefix; LaraNet's parse is strict and returns null.
  - pt `forHumans`/`abbreviate`: the units are translated, a documented extension.
  - `spell`/`spellOrdinal` outside English: .NET has no ICU spell-out.

  None of them hides a failure. The patterns are narrow (exact case ids). The pt `forHumans` entry covers only `pt`: pt_BR falls back to English units and matches Laravel.
- **My original C# probe, rerun against the new DLL.** Of 412 cases, 32 differ from PHP, and all 32 are covered by the documented differences. My first diff also showed ` ` against the raw character; that was my serializer's escaping, so the comparison above uses decoded values.

### Each finding, reproduced again

| Finding | What I ran | Result |
|---|---|---|
| m1 | `percentage(2.5)`, `(0.125, max 2)`, `(12.345, 2)` in every locale, plus 10 edge cases | Matches PHP |
| m2 | pt `US$ 12,50`, `JP¥`; es `12,50 GBP`; fr `£GB`; en `CHF 12.50`; 18 currencies in 8 locales | Matches PHP within the documented table. In `ja` (outside the table), MXN and CNY get the common symbol, which is the documented gap. |
| m3 | The `email`/`*` typed-wildcard case | `Any string too long (typed wildcard)`, as Laravel |
| m4 | `choice(1.1 + 2.2)` gives `3.3 apples`; 18 `:count` edge values against PHP (`1e15`, `1e16`, `1e20`, `1.5e300`, `7e-10`, `2.5e-7`, `-0.0`, `1/3`, `123456789012345678`, ...) | All identical to PHP |
| m5 | `"Thanks :D"` with `@lang('messages.thanks')` | Builds clean |
| m6 | `@foreach (var lang in Model)` with `Views_T3.Render(model)` | Compiles and renders |
| m7 | `__html` | See "Attack on `__html`" below |
| m8 | 15 `Accept-Language` headers against Symfony | `PT`, `ZH`, `EN-us`, `zh-hant`, `zh-Hant-TW`, `sr-Latn-RS` and `Pt-br` match. `*`, `de, pt;q=0`, `i-klingon` and `x-pig-latin` give null where Symfony gives the first supported locale, which is the documented difference. Two malformed headers differ; see nit v3. |
| m9 | AOT log, Spanish ordinal, framework lines | The AOT log has the run line; `Number.Ordinal(1, "es")` is `1.º`; the framework lines are now compared line by line with Laravel's files (`FrameworkLinesAreLaravelsEnglishFilesLineForLine`, recorded `framework#*`). The AOT scope note is accurate (decision record line 106). |
| n1 | `{"a": {"b.c": ...}}` with `__("messages.a.b.c")`, and `__(key: "...")` | Both are now LN111 |
| n2 | `Has("messages.empty")` on an empty group | `False` |
| n3 | `Choice(..., ("count", null))` | `3 apples` |
| n4 | `Number::parse` | A documented difference |
| n5 | The error page and a controller's locale | Covered by `N5_AnErrorPageKeepsTheLocaleTheControllerChose`; checked by reading |
| n6 | Allocations | `Get` with one replacement now allocates 80 B (its result) instead of 496 B, and 0 B without a replacement. A `Choice` on a conditional line (`{0} none\|[1,*] :count apples`) still allocates 816 B, from the selector's splitting. That is left for the pending benchmark. |
| n7 | Casting `GetGroup` to `IDictionary` and writing to it | Throws `NotSupportedException` (`ReadOnlyDictionary`) |
| n8 | `lang.HtmlLang` | `pt_BR` gives `pt-BR`, `zh_Hant_TW` gives `zh-Hant-TW` |
| n9 | `@lang('He said "hi"')` | Read as the key, as PHP reads it (now LN111 when that key is missing) |

### Attack on `__html`

I rendered a scratch view with a payload of `<img src=x onerror=alert(1)>"'&amp;` as the replacement value. The line was `Read <a href="/docs">the docs</a>, :name :NAME :Name`.

- **Text, `<script>`, comment, `<textarea>` and `{!! !!}`:** the line's markup is kept and every value is encoded. `:NAME` is upper-cased before encoding, so it becomes `&lt;IMG ...&amp;AMP;`, not a broken entity.
- **Quoted attributes (`title="..."`, `data-x='...'`, `href="..."`):** the whole text is encoded, markup included.
- **Between attributes:** CS0619 (matrix).
- **Stored XSS through the missing-key fallback: not possible.** `{{ __html(Model) }}` with a user-supplied key that has no line prints the key encoded. A key naming a group is printed as plain text. A JSON sentence key whose line is `""` falls back to the key, encoded. A missing-key handler that returns `<b>handler:...</b>` is encoded too. User input can only select a line the developer wrote; it never becomes markup.
- **The 17 new matrix cells:** the `__html()` row runs the payload as a replacement through every M10 place. Text and attribute places expect the encoded echo, and the place between attributes expects CS0619. The row uses a framework line without markup, so the markup-keeping half is covered by `M7_*` and by my render above.
- **A nested `__html` result passed as a replacement** is double-encoded, so the inner markup shows as text. This is safe; see nit v2.

### ICU under Native AOT: it works

I did a throwaway publish of a copy of the proof's setup with `InvariantGlobalization=false`, `PublishAot=true` and `TreatWarningsAsErrors`.

- The publish exits 0 with 0 warnings.
- The native binary prints exactly what the JIT run prints, for example:
  - pt: `1.234.567,891`, `US$ 1.234.567,89`, `12,34%`, `terça-feira, 15 dezembro 2026`, `1º`, `há 2 horas`, `1,2 MB`;
  - de: `1.234.567,89 $`, `12,34 %`, `Dienstag, 15 Dezember 2026`.
- The binary loads the system ICU at run time, as a JIT app does, so the host needs libicu.

The scope note is acceptable as written, because it says exactly what the proof covers. Since ICU does work under AOT, the implementer can now prove it in the repo. Suggested: a second proof configuration, or a separate page, with `InvariantGlobalization=false` that checks pt numbers and dates.

### New findings

**v1 (minor): a Laravel closure tag replacement is LN112.**

- **Reproduction:** `{{ __html("messages.tag", ("b", (Func<string, string>)(s => "<em>" + s + "</em>")), ("name", Model)) }}` with the line `"Click <b>here</b> :name"`. The build fails with `error LN112: The replacement 'b' is not a placeholder of the 'en' line of 'messages.tag'`. The same happens with `__()`.
- **Expected:** the parity table lists closure tag replacements as Same (`TagReplacements*`), so a template should be able to use them with a literal tuple.
- **Fix:** in `SuppliedNames`, treat a tuple whose value is a lambda or anonymous method (or is typed `Func<string, string>`) as a tag. Check that the line contains `<b>...</b>` instead of `:b`.
- **Verdict:** CONFIRMED. This was already there before; I missed it in the first review.

**v2 (minor): `__html` calls the missing-key handler three times.**

- **Reproduction:** `{{ __html(Model) }}` with a missing key and a counting handler gives `calls=3`. `__()` calls the handler once.
- **Cause:** `Translator.GetHtml` looks up twice on the missing path, and `Lang.GetHtml` calls `Lines.Get` once more for `Text`. A handler that logs or reports missing keys therefore triples its reports.
- **Expected (Laravel):** `handleMissingTranslationKey` runs once per `get`.
- **Fix:** look up once, then derive both the HTML and the text from that one result.
- **Verdict:** CONFIRMED.

**Nits:**

- **v3. Two malformed `Accept-Language` headers differ from Symfony.**
  - `en;q=abc, pt`: Symfony picks pt (an unreadable q counts as 0); LaraNet picks en (it keeps q=1).
  - ` pt ; q = 0.8 , en;q=0.9`: Symfony picks en; LaraNet picks pt, because it ignores `q = 0.8` with spaces.

  Both headers are invalid under RFC 9110, so this is harmless.
- **v4. A small negative that rounds to zero loses its sign.** `percentage(-0.001)` and `percentage(-0.5)` give `0%` where ICU gives `-0%`, and `currency(-0.004)` gives `$0.00` where ICU gives `-$0.00`, in all 8 locales. Dropping the sign is arguably better, but it is not in `documented-differences.json` or the parity table: document it there, or match ICU.
- **v5. A `TranslatedHtml` passed as a replacement to `__html` is double-encoded,** so the nested markup shows as text. This is safe. Document it, or write an `HtmlContent` value without encoding it.

## Inertia sharing review

This review covers the uncommitted diff on top of `cdeac1f`: `InertiaTranslations`, `[ShareTranslations]` and the `TranslationKey` union, `POST /inertia/locale` and `GET /inertia/translations/{locale}`, `resources/js/i18n/` (laravel-vue-i18n 2.9.0 with `laravel.ts`), the translated Vue pages, the moved test ports and the `FakeSsrServer` change.

**Verdict: PASS.** 0 critical, 0 major, 2 minor, 4 nits.

### Runs

| Run | Result |
|---|---|
| Full suite (`taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release`) | 2509/2509 passed, 0 skipped, 0 failed, no "aborted". This includes the M11 differential (`InertiaDifferentialM11Tests`) and the Node tests (`vue-tsc`, client conformance). |
| `InertiaTranslationsM14Tests`, detailed log | 6/6 passed. Prints "303 cases, 2 listed JavaScript number differences". |
| `scripts/run-m11-browser.sh` (CSR, then SSR) | 11 passed in CSR and 11 passed in SSR, exit 0. |
| `tests/LaraNet.Views.AotProof`, Native AOT publish and run | 0 warnings, exit 0, prints the OK line (which includes `__html()` in pt and en). |
| `tests/LaraNet.Inertia.AotProof`, Native AOT publish and run | 0 warnings, exit 0, prints the OK line. |
| Throwaway Playwright probes (P1 to P4, outside the repo, run through a copy of the browser script in CSR and SSR) | See the findings below. |

### Minor

- **i1. A link prefetched before a language switch shows the page in the old language after it.**
  - *Repro (P1, CSR and SSR):*
    1. On `/inertia` in English, hover Posts (`<Link prefetch>`); the prefetch is made.
    2. Switch to Português.
    3. Click Publicações.
  - *Actual:* the Posts page renders in English (`h1="Posts"`, `lang=en`, English nav). It is still English 4 seconds later, while the session locale is pt. The next visit is Portuguese again.
  - *Cause:* @inertiajs/core flushes only the current URL's prefetch after a visit (`router.flush(page.get().url)`). So the cached `/inertia/posts` response, with `locale: "en"` and the English once key, is used. `installI18n`'s watcher then calls `loadLanguage('en')`.
  - *Fix:* flush the prefetch cache in `switchLocale`, for example `router.post('/inertia/locale', { locale }, { preserveScroll: true, onSuccess: () => router.flushAll() })`. Add the probe as a browser test.
- **i2. The shared lines have no content version, so an open tab and the SSR server keep stale lines after a change to the line files.**
  - *How:*
    - The once key is `laranet.translations.{locale}` and has no expiry.
    - The asset version is the Vite manifest hash, which a change that only touches `lang/` does not alter.
    - An open tab therefore keeps sending `X-Inertia-Except-Once-Props: laranet.translations.en`, and the server keeps skipping the prop.
    - The SSR process keeps its own copy. In `index.ts`, `remember()` ignores a locale it has seen, and laravel-vue-i18n's `I18n.loaded` is static. So the Node SSR server renders the first lines it saw for each locale until it restarts.
  - *Effect:* after a lang-only deploy, SSR HTML has the old text and the browser hydrates with the new text. That gives a hydration mismatch, and pages keep the old wording.
  - *Fix:* put a hash of the lines in the once key (`laranet.translations.{locale}.{hash}`), and key `remember()` by it.
  - *Evidence:* code reading of `InertiaTranslations.Share`, `index.ts` `remember`, and `I18n.loaded` in `laravel-vue-i18n/dist/index.mjs`. I did not run a deploy.

### Nits

- **i3. Browser Back after a switch shows the earlier page in its earlier language.**
  - P3: Home in English, then Sign in, then switch to pt, then Back. Home shows English and `<html lang>` returns to `en`. Forward shows Portuguese, and the next visit follows the session.
  - This is how Inertia restores history snapshots, so it is defensible. Document it, or have the watcher ignore `locale` on `navigate` events of type `history`.
- **i4. The Inertia AOT proof does not exercise `InertiaTranslations`.** Neither the once prop nor `Respond`'s `GetTypeInfo` cast runs under Native AOT. The type is in `InertiaJsonContext`, so it should work, but that is analysis, not a run. Add a shared `[ShareTranslations]` prop to `LaraNet.Inertia.AotProof`.
- **i5. `$t` and `$tChoice` are not typed.**
  - The header comment of `resources/js/i18n/index.ts` says pages may use "$t / $tChoice in templates", with keys typed as `TranslationKey`.
  - The package declares no `ComponentCustomProperties`, and the app adds none. So `$t` is not declared for `vue-tsc`, and a page using it would not get the key check.
  - No page uses `$t` today. Fix the comment, or add the augmentation with `TranslationKey`.
- **i6. `GET /inertia/translations/{locale}` checks the wrong list.** It accepts a locale from `translator.Locales` (every locale with lines), not `SetLocale.SupportedLocales`. With a restricted `TranslatorOptions.SupportedLocales`, the endpoint still serves the lines of a locale the app does not offer. Those lines are public application text, so nothing leaks.

### Checked and found sound

- **Translations endpoint.**
  - Exact ordinal match against the catalog's locales. `PT`, `pt_BR`, `..%2Fen`, `en%2F..` and `php_en` give 404; `%00en` gives 400.
  - Only the fixed `messages` group is served: 57 keys for pt, all `messages.*`. `validation`, `auth`, JSON sentence lines and the framework groups are not shared.
  - The per-catalog cache is bounded, because the locales are validated: `LocaleRequest` checks the posted value and `SetLocale` checks session, user and header values.
- **Locale switch.**
  - Without a token it gives 419.
  - An invalid locale (`xx`, `../en`) fails `LocaleRequest` validation and redirects back.
  - `Redirect.Back` only follows a local Referer or the session's previous URL, so a cross-origin Referer cannot cause an open redirect.
  - No privilege changes, so not regenerating the session is correct.
- **XSS.**
  - No `v-html` anywhere in `resources/js`. All translated text goes through `{{ }}`, Vue's SSR escaping, `@lang` in the root view's `<title>`, or `Head :title`.
  - Replacements that carry user data (a post title, an author name) only reach escaped interpolation or flash text.
- **Once-prop semantics.**
  - Each full response lists only the current locale's key. The history state after a switch holds only `laranet.translations.pt`. So a switch back to `en` is not listed in `X-Inertia-Except-Once-Props`, and the server sends the English lines again (P2: `except=laranet.translations.pt`, response `translations=en`).
  - A history restore from another document followed by a switch renders correctly (P2).
  - SSR first visits in pt show no English from the first byte through hydration (the new browser test, both modes).
  - Partial reloads and the 419 error page carry or keep the prop.
- **Fallback filling.**
  - Keys missing in the locale come from the fallback locale. A key that is a group in the locale is not taken from the fallback, as on the server.
  - The client uses the fallback locale's plural rule for those keys. The `fallback#ru#*` cases cover this.
- **Parity.**
  - 303 client/server cases agree, and the 2 listed 1e15 gaps are real, because JavaScript has one number type. The test asserts that they still differ.
  - The patch is robust against a silent undo:
    - `laravel-vue-i18n` is pinned exactly (`2.9.0`) in `package.json` and the lockfile.
    - The conformance test runs the real package with the patch.
    - Unpatched, the package gives a different result on a `$&` value (`Hi :name!` instead of `Hi $&!`) and throws on a null value, so an update that bypassed `makeReplacements` or `wTransChoice` would fail the suite.
  - `vue-tsc` fails on a misspelled key (`AKeyWithNoLine_FailsVueTsc`). No page builds a key dynamically.
- **Regressions.**
  - The port moves remove real collisions that exist on `main`:
    - M14 runtime tests on 19140–19147 against M11 pages (19140–19142) and the differential (19143).
    - `FakeSsrServer` 19131/19132 against M13 `BrowserContractM13Tests` (19131/19132).
  - After the change, no port number in 18900–19999 appears in more than one test file. 19127 is used twice, but within `InertiaSsrM11Tests`, which xUnit runs sequentially; 19139 is the deliberately unbound "down" URL.
  - `FakeSsrServer.DisposeAsync` calling `Close()` alone is correct: `Close` aborts the listener, and the pending `GetContextAsync` faults into the caught exception.
