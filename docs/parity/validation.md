# Validation parity with Laravel 12

The M15 parity table. Every built-in rule in Laravel 12's
[validation documentation](https://laravel.com/docs/12.x/validation) (109 `rule-*` anchors in `laravel/docs`
branch `12.x`; 13.x adds `array_keys`) and every validator feature has its LaraNet equivalent or the reason it is
left out. The reference implementation is `illuminate/validation` v12.77.0 (commit `3cc526c`), with
`egulias/email-validator` 4.0.5, `nesbot/carbon` 3.15.2 and `ramsey/uuid` 4.10.0.

LaraNet's validator lives in `LaraNet.Core.Validation` (`src/LaraNet.Core/Validation`). It is a port of
`Illuminate\Validation\Validator` and its concerns, not a wrapper: rule strings are parsed as
`ValidationRuleParser` parses them, wildcards expand as `explodeWildcardRules` expands them, and messages come from
M14's `validation.json` lines through `ValidationMessages`. Built-in rules are a `switch`, rule objects are classes, and
nothing uses reflection, so the validator runs under Native AOT (`tests/aot/LaraNet.Validation.AotProof`). The
[M15 decision record](../decisions/2026-12-15-m15-validation.md) explains the design.

## How parity is checked

- **Conformance corpus.** `conformance/m15-laravel/make-cases.py` writes 11,628 cases (`cases.json`): every rule over a
  matrix of value types, dependent rules over their trigger values, size rules over strings, numbers, arrays and
  files, 18 uploaded-file fixtures (real PNG, JPEG, GIF, WebP, BMP, SVG, PDF, CSV, PHP, JSON, Latin-1 text, a file
  without an extension, a failed upload, ...), dates and formats, e-mail, URL, IP, UUID, time zones, wildcards,
  features (custom messages and attributes, `bail`, `sometimes`, `exclude_*`, `validated()`), rule objects, `exists`
  and `unique` against typed tables, 51 tests ported from Laravel's `ValidationValidatorTest`, and 63 cases added after the M15 review (wildcards,
  `validated()`, `exclude_*` and `distinct` over lists, `regex` without `u` (bytes, octal and `\x` escapes, `\h`, `\v`, `\b`), PCRE's backtrack limit, `decimal`, and
  `unique`/`exists` on arrays).
  `laravel.php` runs Laravel's real `Validator` (a container, the translator over the framework's `validation.php`, an
  SQLite presence verifier, and PHP warnings turned into exceptions as a Laravel app does) and records, per case,
  whether it passes, the messages by attribute and `validated()`, or the exception it throws. The recording
  (`recorded/laravel.json`) is committed.
- **Comparison without PHP.** `ValidationConformanceM15Tests` replays every case through LaraNet and compares the
  answer with the recording: pass/fail, every message, the order of attributes, `validated()`, and whether it throws.
  **11,624 of 11,628 match; the 4 others are the documented differences below**, read by the test from
  `documented-differences.json`. The test fails when a documented case starts matching Laravel, or when a case
  differs and is not documented. `LARANET_M15_DUMP=<file>` writes every mismatch.
- **Unit tests.** `ValidationM15Tests` (the validator API, rule objects, the PCRE converter, `current_password`,
  locales, HTML forms), `FormRulesM15Tests` and `FormRulesHttpM15Tests` (form requests through the generated dispatcher,
  Precognition), `ValidationGeneratorM15Tests` (LN200-LN210 and the generated data), `ReviewFixesM15Tests` (one
  test per finding of the M15 review: Precognition never runs the action, 20,000-item inputs, linear `decimal`,
  `regex` time limits), `PresenceVerifierM15Tests`
  (`unique`/`exists` on PostgreSQL), and `SampleRulesM15Tests` (the migrated sample forms against the hand-written
  checks they replace).

## Rules

All 109 are implemented. "Corpus" counts the conformance cases that use the rule (a case can use several).

| Laravel 12 rule | Implemented | LaraNet | Corpus | Notes |
|---|---|---|---:|---|
| accepted | Yes | `accepted` | 61 |  |
| accepted_if | Yes | `accepted_if` | 85 |  |
| active_url | Yes | `active_url` | 9 | DNS lookups use .NET's resolver (A/AAAA). Only cases that fail before any lookup are in the corpus. |
| after | Yes | `after` | 199 | Carbon/`strtotime` semantics, including other fields as the comparison date. |
| after_or_equal | Yes | `after_or_equal` | 53 |  |
| alpha | Yes | `alpha` | 127 |  |
| alpha_dash | Yes | `alpha_dash` | 105 |  |
| alpha_num | Yes | `alpha_num` | 104 |  |
| anyof | Yes | `Rule.AnyOf(...)` | 3 | A rule object, as in Laravel (`Rule::anyOf`). |
| array | Yes | `array` | 169 |  |
| ascii | Yes | `ascii` | 52 |  |
| bail | Yes | `bail` | 44 | Feature row below. |
| before | Yes | `before` | 85 | As `after`. |
| before_or_equal | Yes | `before_or_equal` | 29 |  |
| between | Yes | `between` | 98 |  |
| boolean | Yes | `boolean` | 215 |  |
| confirmed | Yes | `confirmed` | 172 |  |
| contains | Yes | `contains` | 47 |  |
| current_password | Yes | `current_password[:guard]` | 0 | Asks an `ICurrentPasswordVerifier` service (sign-in is M17). Unit-tested, not in the corpus: it needs a signed-in user. |
| date | Yes | `date` | 102 | `strtotime` and `date_parse` ported for the formats Laravel apps send; see difference 3. |
| date_equals | Yes | `date_equals` | 83 |  |
| date_format | Yes | `date_format` | 317 | PHP's `DateTime::createFromFormat`, ported. |
| decimal | Yes | `decimal` | 95 |  |
| declined | Yes | `declined` | 59 |  |
| declined_if | Yes | `declined_if` | 84 |  |
| different | Yes | `different` | 86 |  |
| digits | Yes | `digits` | 33 |  |
| digits_between | Yes | `digits_between` | 23 |  |
| dimensions | Yes | `dimensions` | 150 | PNG, GIF, JPEG, WebP, BMP and SVG sizes read from the bytes. Also `Rule.Dimensions()`. |
| distinct | Yes | `distinct` | 54 | `strict` and `ignore_case`. |
| doesnt_contain | Yes | `doesnt_contain` | 24 |  |
| doesnt_end_with | Yes | `doesnt_end_with` | 23 |  |
| doesnt_start_with | Yes | `doesnt_start_with` | 23 |  |
| email | Yes | `email` | 418 | egulias/email-validator 4 (`rfc`, `strict`), PHP's `FILTER_VALIDATE_EMAIL` regexes (`filter`, `filter_unicode`), `dns` and `spoof` ported; see differences 4 and 5. |
| encoding | Yes | `encoding` | 101 | PHP's `mb_check_encoding` for the encodings .NET knows; see difference 8. |
| ends_with | Yes | `ends_with` | 23 |  |
| enum | Yes | `Rule.Enum<TEnum>()` with `Only`/`Except` | 13 | A rule object. Backed enums become C# enums: the value matches a member name or, for a number, its value (`tryFrom` with PHP's coercion). |
| exclude | Yes | `exclude` | 43 | Feature row below. |
| exclude_if | Yes | `exclude_if` | 173 |  |
| exclude_unless | Yes | `exclude_unless` | 171 |  |
| exclude_with | Yes | `exclude_with` | 84 |  |
| exclude_without | Yes | `exclude_without` | 168 |  |
| exists | Yes | `exists` | 36 | As `unique`; an array value uses one `COUNT(DISTINCT)` query, as Laravel does. |
| extensions | Yes | `extensions` | 59 |  |
| file | Yes | `file` | 177 | `ValidationFile` from an upload (`IFormFile`) or bytes. |
| filled | Yes | `filled` | 59 |  |
| gt | Yes | `gt` | 270 |  |
| gte | Yes | `gte` | 265 |  |
| hex_color | Yes | `hex_color` | 50 |  |
| image | Yes | `image` | 120 | The type comes from the content (signature table); see difference 6. |
| in | Yes | `in` | 74 |  |
| in_array | Yes | `in_array` | 173 |  |
| in_array_keys | Yes | `in_array_keys` | 25 |  |
| integer | Yes | `integer` | 316 |  |
| ip | Yes | `ip`, `ipv4`, `ipv6` | 187 | `filter_var` with `FILTER_VALIDATE_IP`, ported. |
| json | Yes | `json` | 52 |  |
| list | Yes | `list` | 42 |  |
| lowercase | Yes | `lowercase` | 76 |  |
| lt | Yes | `lt` | 266 |  |
| lte | Yes | `lte` | 265 |  |
| mac | Yes | `mac_address` | 48 |  |
| max | Yes | `max` | 246 |  |
| max_digits | Yes | `max_digits` | 23 |  |
| mimes | Yes | `mimes` | 150 | As `image`. |
| mimetypes | Yes | `mimetypes` | 54 | As `image`. |
| min | Yes | `min` | 185 |  |
| min_digits | Yes | `min_digits` | 22 |  |
| missing | Yes | `missing` | 40 |  |
| missing_if | Yes | `missing_if` | 84 |  |
| missing_unless | Yes | `missing_unless` | 84 |  |
| missing_with | Yes | `missing_with` | 85 |  |
| missing_with_all | Yes | `missing_with_all` | 100 |  |
| multiple_of | Yes | `multiple_of` | 127 | Arbitrary precision (BigNumber), as Laravel's Brick\Math. |
| not_in | Yes | `not_in` | 47 |  |
| not_regex | Yes | `not_regex` | 26 | As `regex`. |
| nullable | Yes | `nullable` | 230 | Feature row below. |
| numeric | Yes | `numeric` | 726 |  |
| present | Yes | `present` | 58 |  |
| present_if | Yes | `present_if` | 84 |  |
| present_unless | Yes | `present_unless` | 84 |  |
| present_with | Yes | `present_with` | 84 |  |
| present_with_all | Yes | `present_with_all` | 99 |  |
| prohibited | Yes | `prohibited` | 40 |  |
| prohibited_if | Yes | `prohibited_if` | 117 |  |
| prohibited_if_accepted | Yes | `prohibited_if_accepted` | 84 |  |
| prohibited_if_declined | Yes | `prohibited_if_declined` | 85 |  |
| prohibited_unless | Yes | `prohibited_unless` | 84 |  |
| prohibits | Yes | `prohibits` | 100 |  |
| regex | Yes | `regex` | 287 | PCRE patterns converted to .NET; see difference 2. |
| required | Yes | `required` | 344 |  |
| required_array_keys | Yes | `required_array_keys` | 25 |  |
| required_if | Yes | `required_if` | 675 |  |
| required_if_accepted | Yes | `required_if_accepted` | 84 |  |
| required_if_declined | Yes | `required_if_declined` | 84 |  |
| required_unless | Yes | `required_unless` | 202 |  |
| required_with | Yes | `required_with` | 88 |  |
| required_with_all | Yes | `required_with_all` | 101 |  |
| required_without | Yes | `required_without` | 85 |  |
| required_without_all | Yes | `required_without_all` | 100 |  |
| same | Yes | `same` | 88 |  |
| size | Yes | `size` | 202 |  |
| starts_with | Yes | `starts_with` | 26 |  |
| string | Yes | `string` | 163 |  |
| timezone | Yes | `timezone` | 153 | PHP's identifier list (tzdata 2026.6) embedded; groups and `per_country` supported. |
| ulid | Yes | `ulid` | 47 |  |
| unique | Yes | `unique` | 50 | Through `IPresenceVerifier`; `EfPresenceVerifier` runs it on EF Core/PostgreSQL. Ignore-by-id and extra where clauses supported; see difference 7. |
| uppercase | Yes | `uppercase` | 52 |  |
| url | Yes | `url` | 173 | `Str::isUrl` regex converted, with protocol lists. |
| uuid | Yes | `uuid` | 275 | ramsey/uuid version parsing for `uuid:N`, `uuid:max`. |
| array_keys (13.x) | No | | 0 | Added in Laravel 13; M15 targets Laravel 12. |

Not documented as rule anchors, also implemented: `sometimes` (76 cases) and the aliases `int` and `bool`.
`Rule::can` (a gate check inside validation) is the one rule object left out: authorization runs as route policies
(`[Can]`, M4) and authentication is M17.

## Rule builders (`Rule.*`)

| Laravel | LaraNet |
|---|---|
| `Rule::in`, `notIn`, `contains`, `doesntContain` | `Rule.In(...)`, `Rule.NotIn(...)`, `Rule.Contains(...)`, `Rule.DoesntContain(...)` (values quoted as Laravel quotes them) |
| `Rule::unique($table, $column)->ignore($id, $idColumn)->where/whereNot/whereNull/whereNotNull/whereIn/whereNotIn/withoutTrashed/onlyTrashed` | `Rule.Unique("table", "column").Ignore(id, idColumn)` with the same methods; `Rule.Unique<TEntity>("Property")` names an EF entity (mapped to its table and column by `EfPresenceVerifier`). A closure `where` is left out: it builds SQL |
| `Rule::exists(...)` with the same conditions | `Rule.Exists(...)` with the same methods; `Rule.Exists<TEntity>(...)` |
| `Rule::enum(Enum::class)->only/except` | `Rule.Enum<TEnum>().Only(...).Except(...)` |
| `File::types()`, `->extensions/min/max/between/size/encoding/dimensions/rules`, `File::image()`, `File::default()`/`defaults()` | `FileRule.Types(...)`, `Rule.File()` with `.Extensions/Min/Max/Between/Size/Encoding/Dimensions/Rules(...)` (sizes in kilobytes or `"1mb"` strings), `Rule.ImageFile(allowSvg)`, `FileRule.Default()`/`Defaults(...)` |
| `Rule::dimensions()->width/height/minWidth/.../ratio` | `Rule.Dimensions()` with the same methods |
| `Password::min()->max/letters/mixedCase/numbers/symbols/uncompromised/rules`, `Password::required/sometimes/defaults` | `PasswordRule.Min(8).Max(..).Letters().MixedCase().Numbers().Symbols().Uncompromised(threshold).Rules(...)`, `PasswordRule.Required/Sometimes/Defaults`, `Rule.Password` for the defaults; `uncompromised` asks an `IUncompromisedVerifier` service (no Have I Been Pwned client ships) |
| `Rule::date()` (`format`, `before/after[OrEqual]`, `between`, `past/future/...Today`), `Rule::numeric()` (`min/max/between/decimal/digits/integer/multipleOf/gt/lt/...`), `Rule::email()` (`rfcCompliant/strict/validateMxRecord/preventSpoofing/withNativeValidation`), `Rule::string()` | `Rule.Date()`, `Rule.DateTime()`, `Rule.Numeric()`, `Rule.Email()`, `Rule.String()` with the same methods |
| `Rule::anyOf([...])` | `Rule.AnyOf(...)` |
| `Rule::requiredIf/excludeIf/prohibitedIf` (bool or closure), `requiredUnless`... | `Rule.RequiredIf(bool or Func<bool>)` and the others |
| `Rule::when/unless($condition, $rules, $default)` | `Rule.When(...)`, `Rule.Unless(...)` (bool or `Func<ValidationInput, bool>`) |
| `Rule::forEach(fn ($value, $attribute) => ...)` | `Rule.ForEach((value, attribute) => ...)` |
| `Rule::array([...keys])` | `Rule.Array(...)` |
| A class implementing `ValidationRule` | A class deriving from `ValidationRule` (`Validate(attribute, value, fail)`); `IImplicitRule`, `IDataAwareRule`, `IValidatorAwareRule` as Laravel's interfaces |
| A closure | `Rule.Closure((attribute, value, fail) => ...)` |
| `Validator::extend/extendImplicit/extendDependent/replacer` | `Validator.Extend/ExtendImplicit/ExtendDependent/Replacer` (process-wide, like Laravel's factory) |

## Validator features

| Laravel | LaraNet | Notes |
|---|---|---|
| `Validator::make($data, $rules, $messages, $attributes)` | `Validator.Make(data, rules, messages, attributes, translator, services)` | `data` is a `ValidationArray` (ordered, PHP-array-like); `ValidationArray.FromJson`, `FormValidationData.For(form)` and `FormValidationData.FromForm(form)` build one |
| String rules `"required\|email\|max:255"` and arrays | The same; `RuleSet` takes a string, a rule object or an array of both per key | A `regex` containing `\|` must be in an array, as in Laravel |
| `bail` | Yes | |
| `sometimes` (rule) and `$validator->sometimes($attr, $rules, $callback)` | Yes | The callback gets the input and, for a nested key, its item |
| `nullable` | Yes | |
| `exclude`, `exclude_if/unless/with/without` | Yes | Excluded attributes leave `validated()`. A form request's bound form is not filtered: read `request.Validated()` (difference 1) |
| `required_*`, `present_*`, `missing_*`, `prohibited_*`, `prohibits` | Yes | |
| Arrays and wildcards (`items.*.name`, `*.id`), `\.` for a literal dot | Yes | Keys expand in Laravel's order (expanded keys after the others); a `.` or `*` inside a data key is kept apart with Laravel's placeholders |
| `validated()`, `safe()`, `safe()->only/except`, `valid()`, `invalid()` | `Validated()`, `Safe()` (`Only`, `Except`, `Has`, indexer), `Valid()` | `invalid()` is left out (rarely used; `Errors.Keys` gives the same). For a form request, `request.Validated()` is the filtered data; the typed form still carries excluded and unvalidated members (difference 1) |
| `excludeUnvalidatedArrayKeys` | `ExcludeUnvalidatedArrayKeys` (default true, as the factory sets it) | |
| `after()` hooks | `Validator.After(v => ...)`, and `IFormRequest.WithValidator(validator)` | |
| `stopOnFirstFailure()` | `Validator.StopOnFirstFailure()`, `IFormRequest.StopOnFirstFailure` | |
| `validate()`, `validateWithBag()`, `ValidationException` (`errors()`, `errorBag`, the "(and N more errors)" message) | `Validate()`, `ValidateWithBag(bag)`, `ValidationException` (`Errors`, `ErrorBag`, `Summarize`) | |
| Error bags on a web redirect (`$errors->login`) | Not implemented | The session flashes one bag (M9). `ValidationException.ErrorBag` carries the name for an app that wants to route it |
| Custom messages (`attribute.rule`, `rule`, `attribute`, wildcards), `attributes()`, `:input`, `:values` display names, fallback messages, `validation.custom.*` and `validation.attributes.*` lines | Yes | Through M14's translator, in the request's locale |
| Typed size messages in a nested custom message (`'min' => ['string' => ...]`) | The flat key `"field.min.string"` | A C# dictionary does not nest; documented difference 9 |
| `$validator->errors()` (`MessageBag`: `has`, `first`, `get`, `all`, `toArray`) | `Errors` (`Has`, `First`, `Get`, `All`, `ToDictionary`) | |
| `$validator->failed()` | `Failed` | |
| Implicit attribute formatting (`setImplicitAttributesFormatter`) | `ImplicitAttributesFormatter` | |
| Presence verifier (`setPresenceVerifier`) | `SetPresenceVerifier`, or an `IPresenceVerifier` service | `LaraNet.Data` ships `EfPresenceVerifier` (`AddLaraNetPresenceVerifier<TContext>()`) |

## Form requests

| Laravel `FormRequest` | LaraNet `IFormRequest` |
|---|---|
| `rules()` | `RuleSet? Rules()`; checked by the generator (LN200-LN210) |
| `messages()`, `attributes()` | `Messages()`, `Attributes()` |
| `prepareForValidation()` | `PrepareForValidation(ValidationArray data)`: changes the data the rules see, not the bound form |
| `withValidator()`, `after()` | `WithValidator(Validator validator)` |
| `$stopOnFirstFailure` | `bool StopOnFirstFailure` |
| `$request->validated()`, `safe()` | `request.Validated()` (extension in `LaraNet.Core.Validation`). Use it, not the form's members, for data that must be validated: the form is not filtered (difference 1) |
| `authorize()` | Not part of M15: routes use `[Can]` policies (M4); authentication is M17 |
| `$errorBag` | Not implemented (see error bags above) |
| Validation of `$request->all()` | Validation of the bound form (see difference 1) |
| A failure answers 422 JSON or redirects back with errors and old input | The same: the dispatcher answers 422, which the web middleware (M9) turns into a redirect with flashed errors and old input |
| Precognition: `HandlePrecognitiveRequests` swaps in `PrecognitionControllerDispatcher`/`PrecognitionCallableDispatcher`, which answer 204 without calling the action; `filterPrecognitiveRules` with `Precognition-Validate-Only` | The same on every route type (API, web, Inertia): a precognitive request never runs the action. A dispatcher generated for a form request validates and answers 204 (or 422); any other handler answers 204 before it runs. The `Precognition-Validate-Only` filter applies only to a request marked precognitive by that guard (`FormValidation.FilterPrecognitiveRules`, Laravel's `*` semantics, nothing cached), then M11's error filter |
| — | A hand-written `Validate()` stays as an escape hatch: it runs after the rules, as an after hook, and its messages are added to theirs |

## Build-time checks

The generator reads `Rules()` when it is a `new RuleSet { ["key"] = ... }` (or `{ "key", ... }`) initializer, in an
expression body or a `return`, and reports at the rule string (the part of a pipe string when the literal has no escapes):

| Id | Severity | When |
|---|---|---|
| LN200 | Warning | A rule name that is not a Laravel rule (it fails at run time unless `Validator.Extend` registers it); suggests the nearest name (a different case, or at most two edits) |
| LN201 | Error | Fewer parameters than the rule needs (Laravel throws `InvalidArgumentException`) |
| LN202 | Error | An invalid parameter: a `regex`/`not_regex` pattern the PCRE converter rejects, or a non-number for a numeric rule (`max:abc`) |
| LN203 | Warning | A key segment that names no member of the form (its value is always missing) |
| LN204 | Error | A wildcard or nested key under a member that is not a collection, dictionary or object |
| LN205 | Error | A rule that always fails on the member's type (`array` on a string, `image` on a non-file, `string` on a number, ...) |
| LN206 | Warning | A field parameter (`same:x`, `required_if:x,...`) that names no member |
| LN207 | Error | A form with rules that generated code cannot reach (private or generic) |
| LN208 | Warning | More parameters than the rule reads (Laravel ignores them) |
| LN209 | Error | A member that looks like an `IFormRequest` member (`Rules()`, `Messages()`, `Attributes()`, `StopOnFirstFailure`, `PrepareForValidation`, `WithValidator`, `Validate()`) but does not implement it (a wrong signature, or a derived type whose base already implements the interface), so validation never calls it |
| LN210 | Warning | `confirmed` on a key whose `{key}_confirmation` field (or `confirmed:field`) names no member: C#'s camelCase names `PasswordConfirmation` `passwordConfirmation` |

LN211-LN219 are reserved for M15.

## Differences

Each is either a documented conformance case (`documented-differences.json`) or covered by a unit test.

1. **The data is the bound form, not the raw request.** A form request is a typed record bound from JSON, the query
   string or an HTML form before validation. The rules see its members by JSON name (camelCase, `[JsonPropertyName]`,
   or `[FromQuery(Name)]`), converted by generated code. A member that is `null` is a missing key: a typed form
   cannot tell `{"a": null}` from `{}`, and leaving it out keeps `sometimes` and `filled` working. A value of the wrong
   type (`"abc"` for an `int`) is a binding error (400 for JSON, the binding message for a query) before any rule runs.
   A JSON context with a naming policy other than camelCase is not followed: rename members with
   `[JsonPropertyName]`. `Validator.Make` over `ValidationArray.FromJson` or `FormValidationData.FromForm` sees the raw
   input, as Laravel does. Two consequences:
   - `confirmed` reads `{key}_confirmation`, so the confirmation member needs
     `[JsonPropertyName("password_confirmation")]`; LN210 warns when no member has that name.
   - The bound form is not filtered. Members excluded by `exclude_*`, and members with no rule, still reach the action
     through the form. Laravel apps read `$request->validated()`; read `request.Validated()` (or `Safe()`) for data
     that must be validated, not the form's members.
2. **Regular expressions.** `regex` and `not_regex` convert the PCRE pattern to .NET (delimiters, the modifiers
   `i m s x u n D A`, possessive quantifiers, POSIX classes, `\Q..\E`, named groups). The `U` and `J` modifiers,
   recursion, branch reset, backtracking verbs, `\K`, `\R`, `\X` and script names are rejected: LN202 at build time,
   and `preg_match()`-style `InvalidOperationException` at run time, as Laravel throws on an invalid pattern.
   - **Unicode.** With `u`, .NET matches UTF-16 code units, so `\w` and `\p{..}` do not match a character outside the
     Basic Multilingual Plane (documented case `strings/𝔘nicode/...`). `alpha`, `alpha_num` and `alpha_dash` do not use
     the regex engine and match such letters as Laravel does.
   - **Without `u`** PCRE matches bytes, and so does LaraNet: the subject and the pattern's non-ASCII characters,
     `\xHH` and octal escapes are matched as UTF-8 bytes, so `.` is one byte, `/i` folds ASCII letters only (not the
     Kelvin sign, not Latin-1 letters), `\w` and `\b` see ASCII words only, and `\h` and `\v` include the bytes A0 and
     85, as PCRE's default tables say.
   - **Time limits.** A pattern that .NET's linear `NonBacktracking` engine accepts runs there, with no limit and the
     true answer. PCRE gives up on a catastrophic pattern at `pcre.backtrack_limit`, where `preg_match` returns false
     and both `regex` (`> 0`) and `not_regex` (`=== 0`) fail. LaraNet's `regex` fails too, but `not_regex` passes,
     because the true answer is "no match" (documented case `review/not-regex-backtrack-limit`). A pattern that needs
     backtracking (lookarounds, backreferences, atomic groups) runs with a 25 ms limit per match; past it, both rules
     fail, as they do in Laravel when `preg_match` returns false. Neither answers 500.
   - **A budget per validation run.** PHP bounds each `preg_match` call by steps (`pcre.backtrack_limit`, 1,000,000,
     about 2 ms on a catastrophic pattern) and has no limit per request. .NET can only bound a match by time, and a
     match that hits the limit costs all of it, so LaraNet also gives each validation run (`Passes()`, so each request)
     one budget of 250 ms for its backtracking `regex`, `not_regex` and `url` matches. Once it is spent, every later
     backtracking match in the run fails at once without running, as a `preg_match` that returns false. Linear-engine
     matches are not charged. So a run spends at most about 275 ms in regex matching, and with a catastrophic pattern
     a later item that Laravel would accept can fail once the budget is spent (`RegexBudgetM15Tests`).
3. **Dates.** `strtotime`, `date_parse`, `DateTime::createFromFormat` and Carbon's parsing are ported for the formats
   the corpus covers (ISO 8601 and its variants, US and European slashes and dots, textual months, relative words and
   offsets, `first/last day of`, `<ordinal> <weekday> of`, ISO weeks, `@timestamps`, time zone names, abbreviations and
   military letters). PHP's dates reach year 0 and before; `DateTimeOffset` starts at year 1, so `0000-00-00` cannot be
   parsed (documented case `date/0000-00-00/after:not a date`). As in Laravel, `date` rejects relative words
   (`tomorrow`: `date_parse` has no year), while `after:tomorrow` accepts them.
4. **`email:dns` and `active_url`.** .NET has no MX lookup: a domain passes when it resolves to an address (MX-only
   domains fail; "null MX" domains with an address pass). Cases that need the network are not in the corpus.
5. **`email:spoof`.** ICU's spoof checker is approximated by script detection per Unicode block (mixed scripts fail,
   with ICU's allowed Latin + Han/Hiragana/Katakana, Han + Hangul and Han + Bopomofo combinations).
6. **File types.** PHP's `finfo` (libmagic) is replaced by a signature table (images, PDF, archives, audio, video, SVG,
   HTML, XML, JSON, CSV, PHP, plain and Latin-1 text); a type it does not know is `application/octet-stream`. The
   extension a type maps to follows Symfony's `MimeTypes`. Every file fixture of the corpus matches.
7. **`unique` and `exists` on PostgreSQL.** `EfPresenceVerifier` converts the value to the mapped column's type, as
   PostgreSQL casts Laravel's string parameters; a value that cannot be converted counts no rows, where Laravel on
   PostgreSQL throws a `QueryException`. A table prefix (`unique:other.users`) is the connection when it is the
   verifier's connection name and a schema otherwise, as Laravel reads a prefix that names no configured connection.
   One verifier serves one `DbContext`. An array value is compared by its first flattened scalar, as Laravel's
   `flattenValue` does for `unique`; for `exists`, a nested array never matches (`EfPresenceVerifier` does not convert
   an array or a file).
8. **`encoding`.** `mb_check_encoding` is ported for UTF-8, ASCII, ISO-8859-1 (and `8bit`/`binary`), UTF-16 and
   UTF-32 (both byte orders). Another name throws `ArgumentException`, as Laravel throws for a name mbstring does not
   know; mbstring's other encodings (Shift_JIS, Windows-1252, ...) are left out.
9. **Typed size messages.** A custom message dictionary cannot nest in C#, so `"field.min.string"` stands for Laravel's
   `'field.min' => ['string' => ...]` (documented case `feature/messages-size-typed`).
10. **No global input middleware.** Laravel apps trim strings and turn `""` into `null` in middleware before
    validation. LaraNet has no such middleware; `PrepareForValidation` does it per form where the app needs it.
