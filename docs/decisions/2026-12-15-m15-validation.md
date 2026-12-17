# M15 · Validation rules with Laravel parity

**2026-12-15 · Implemented, benchmarks pending.** LaraNet has a port of Laravel 12's validator (`illuminate/validation`
v12.77.0). It implements all 109 built-in rules in the 12.x documentation, both rule syntaxes (Laravel's strings and a
typed `Rule` builder) and Laravel's validator features. Messages come from M14. Form requests declare `Rules()`. A
source generator checks the rule strings and the form's members at build time (LN200–LN210) and writes the code that turns a bound form into
validation data without reflection. `unique` and `exists` run on EF Core/PostgreSQL. A recording of Laravel's own
`Validator` over 11,628 cases is committed, and the test replays it without PHP: 11,624 cases match, and the other 4
are documented differences. The [M15 review](#review-findings-and-fixes) found 2 critical, 4 major, 6 minor and 3
nit issues; all are fixed, each with a test that fails without its fix. A Native AOT publish of an app that validates JSON, an upload and direct `Validator.Make`
calls has no warnings and runs. Both sample apps now use rules instead of hand-written checks. The
[benchmarks](../../ROADMAP.md#m15--validation-rules-with-laravel-parity) have not been run. They will run with the
other benchmarks on a quiet machine.

## What we built

The validator is in [LaraNet.Core/Validation](../../src/LaraNet.Core/Validation/), the generator is in
[LaraNet.Generators/Validation](../../src/LaraNet.Generators/Validation/), and the EF Core presence verifier is in
[LaraNet.Data/Validation](../../src/LaraNet.Data/Validation/). The [parity table](../parity/validation.md) lists every
rule and feature, with its LaraNet equivalent or the reason it is left out.

| Roadmap item | What exists |
|---|---|
| Parity table | [docs/validation/parity.md](../parity/validation.md) has 109 rule rows, each with its corpus case count. `array_keys` (13.x only) is marked "No". It also covers the rule builders, validator features, form requests, build-time checks and 10 numbered differences |
| Syntax | `Validator.Make(data, rules, messages, attributes)` takes Laravel's strings (`"required\|email\|max:255"`), arrays of strings and rule objects, and wildcard keys. The `Rule` builder has `In`, `NotIn`, `Unique` (`Ignore`, `Where*`), `Exists`, `Enum` (`Only`, `Except`), `File`/`ImageFile` (`Types`, `Min`/`Max`/`Between`, `Dimensions`), `Password` (`Min`, `Letters`, `MixedCase`, `Numbers`, `Symbols`, `Uncompromised`), `Dimensions`, `Date`, `Numeric`, `Email`, `Contains`, `DoesntContain`, `RequiredIf`/`RequiredUnless`, `ExcludeIf`/`ExcludeUnless`, `ProhibitedIf`/`ProhibitedUnless`, `When`/`Unless`, `AnyOf`, `ForEach` and `Closure`. Custom rules extend `ValidationRule` (Laravel's `ValidationRule`) and may implement `IImplicitRule`, `IDataAwareRule` or `IValidatorAwareRule`. `Validator.Extend`, `ExtendImplicit` and `ExtendDependent` register named rules |
| Build-time checks | `ValidationGenerator` reads each `Rules()` initializer. LN200 flags an unknown rule and suggests the nearest name (a different case, or at most two edits). LN201 and LN208 flag too few and too many parameters. LN202 flags an invalid parameter (a PCRE pattern .NET cannot run, or a non-number for a size rule). LN203 flags a key segment that names no member, LN204 a path through a scalar, LN205 a rule that cannot apply to the member's type, LN206 a field parameter that names no member, and LN207 a form that is inaccessible or generic. LN209 flags a member that looks like an `IFormRequest` member but does not implement it, so validation never calls it; LN210 a `confirmed` rule whose confirmation field names no member. LN211–LN219 are reserved |
| Execution | Size rules use the data type: string length, number value, array count, or file size in kilobytes. `numeric` and `integer` make sizes numeric, as in Laravel. Files are `ValidationFile` (from `IFormFile` or bytes), with type detection by signature. `EfPresenceVerifier` runs `unique`/`exists` with parameterized SQL on the request's `DbContext`, with ignore-by-id, `where`/`whereNot`/`whereNull`/`whereIn` and entity or table names. Messages come from M14's `validation.json`, with `:attribute`, `:min`, `:values`, `:other`, `:date`, custom messages, custom attributes and the `attributes` group |
| Integration | `IFormRequest` adds default members `Rules()`, `Messages()`, `Attributes()`, `StopOnFirstFailure`, `PrepareForValidation(data)` and `WithValidator(v)`. `Validate()` now has a default body and stays as an escape hatch: its errors are appended after the rule errors. JSON bodies, query strings (M10) and HTML forms (M9) all run through `FormValidation.Run`. `request.Validated()` returns `validated()`. A precognitive request never runs the action, on any route type: a generated form-request dispatcher validates and answers 204 or 422, and any other handler answers 204 before it runs, as Laravel's precognition dispatchers do. With `Precognition-Validate-Only`, only the listed rules run, as Laravel's `filterPrecognitiveRules` does. The issue tracker (`CreateIssueRequest`, `UpdateIssueRequest`, `IssueListQuery`, `SearchQuery`) and the publishing app (draft create and update, login, locale, upload) no longer have hand-written checks |
| Conformance | [conformance/m15-laravel](../../conformance/m15-laravel/): `make-cases.py` writes 11,628 cases, including 51 ported from Laravel's `ValidationValidatorTest` and 63 added by the review. `laravel.php` runs Laravel's real validator over them, and `recorded/laravel.json` is committed. `ValidationConformanceM15Tests` compares pass/fail, every message, attribute order, `validated()` and exceptions |
| AOT | [LaraNet.Validation.AotProof](../../tests/aot/LaraNet.Validation.AotProof/) is a Kestrel app that tests a JSON form with nested wildcards, `Rule.In`, a regex and custom attributes, and a multipart upload with `Rule.ImageFile()`, dimensions and `max`. It also calls the engine directly |
| Benchmarks | Not run |

## Key decisions

- **A port, not a wrapper or a new design.** The parser, wildcard expansion, implicit rules, `bail`, `sometimes`,
  `exclude_*`, message lookup order and `validated()` follow Laravel's code line by line. Only a port can match the
  recording's message order and `validated()` shape. FluentValidation and DataAnnotations would need a
  translation layer, and that layer would differ in every corner the corpus tests.
- **The data is the typed form.** The action binds the form request first (JSON, query string or HTML form). Generated
  code then turns it into a `ValidationArray` with the JSON names. A `null` member is a missing key. This keeps
  binding errors (wrong JSON type) where M9/M10 put them, and keeps `sometimes`/`filled` correct. A typed form cannot
  tell `null` from a missing key. Laravel's raw-input view is still available through `Validator.Make` over
  `ValidationArray.FromJson` or `FormValidationData.FromForm` (used for the upload).
- **Registration by module initializer.** The generator registers each form's converter in a `[ModuleInitializer]`
  (`FormValidationData.Register<T>`). Core finds converters without reflection and without the dispatcher generator,
  so the generator does not touch M9/M10/M11 code. A form with rules but no converter throws a clear exception.
- **Diagnostics read the rule initializer only.** The generator checks literals in `Rules()` (expression body or
  `return`). Rules built at run time (variables, helpers) cannot be checked, so the generator skips them
  and reports nothing. The checker and the validator share `RuleCatalog.cs` and `PcreSyntax.cs` (linked into the generator). The
  build and the run time therefore agree on rule names, parameter counts and accepted patterns. Unknown-rule and
  unknown-member findings are warnings, because a rule may be registered at run time with `Validator.Extend`. An
  unknown rule that is still unregistered when it runs throws, as Laravel's missing `validateFoo` method does. Shape
  and parameter errors are build errors.
- **`Validate()` stays, and its errors are appended.** A form may keep a check that no rule covers. Its errors are
  added after the rule errors for the same key, so the first message stays the rule's message.
- **A precognitive request never reaches the action.** Laravel's `HandlePrecognitiveRequests` binds
  `PrecognitionControllerDispatcher` and `PrecognitionCallableDispatcher`, whose `dispatch()` resolves the parameters
  (which validates a form request) and then calls `abort(204, headers: ['Precognition-Success' => 'true'])`. The
  router does the same for every route type: a dispatcher generated for a form request registers itself
  (`Precognition.RegisterDispatcher`), marks the request as guarded, validates, and answers 204 or 422 without calling
  the action; any other handler gets the 204 before it runs. The `Precognition-Validate-Only` filter (Laravel's
  `filterPrecognitiveRules`, `*` matching one or more characters other than `.`) applies only to a guarded request,
  so a header can never turn rules off on a path that would go on to run the action. Patterns are matched by a small
  segment matcher, not compiled into cached regexes.
- **Linear on large input.** Wildcard expansion, the rule table, `ValidationArray` (PHP's next free element, removal
  by holes), `validated()`, `exclude_*`, `distinct`, `in_array` and the primary-attribute lookup are linear or
  n log n. `decimal`, `alpha*:ascii` and the password rules are hand-written scans instead of regexes. `regex` and
  `not_regex` run on .NET's `NonBacktracking` engine when the pattern allows it, and otherwise stop at 25 ms per
  match, where both rules fail as they do in Laravel when `preg_match` returns false. The URL rule uses the linear
  engine.
- **One regex time budget per validation run: 250 ms, and 25 ms per match** (review V1-1). PCRE stops a match after
  1,000,000 backtracking steps, about 2 ms on a catastrophic pattern, but has no per-request limit; .NET can only
  stop a match by time, and a stopped match costs its whole limit, so 100 items at 100 ms each took 10 s. 25 ms per
  match is about ten times PCRE's cost, which keeps a legitimate match on a slow or busy machine from being cut
  short, and still stops a catastrophic one quickly. 250 ms per run is ten such matches: enough that an ordinary
  form with a few backtracking patterns never meets it, and small enough that one request costs at most about
  275 ms of regex time, close to Laravel's measured 230 ms for 100 catastrophic items. Once the budget is spent,
  later backtracking matches fail without running, as a `preg_match` returning false; the answer is a 422. Linear
  matches are not charged.
- **The EF verifier converts values to the column type.** On PostgreSQL, Laravel's string parameters are cast by the
  server. The verifier converts in .NET instead, through the EF relational model. When the conversion fails, the value
  counts no rows, where Laravel throws. A table prefix that is not the verifier's connection name is a schema, as in
  Laravel when the prefix names no configured connection. The verifier is registered per `DbContext` with
  `AddLaraNetPresenceVerifier<TContext>()`.
- **Laravel throws where it throws.** Too few parameters (`requireParameterCount`) and invalid regex patterns throw
  `InvalidOperationException`, as Laravel's `InvalidArgumentException` and `preg_match()` warning do. The
  corpus records these exceptions.

## Sample-app migration: behaviour changes accepted

`SampleRulesM15Tests` compares each migrated form with the hand-written check it replaces, over grids of input, in
English and Portuguese. Where the results differ, Laravel's rule is kept. The differences are:

- Login: `email` uses Laravel's RFC check instead of "contains `@`". A password of spaces fails `required`, because
  Laravel treats whitespace-only strings as empty.
- Locale: a missing locale now gets the `required` message instead of the `in` message.
- Upload: a named 0-byte file passes `required|file`, as in Laravel.
- Issue tracker titles: length counts code points (`mb_strlen`), where the old check counted UTF-16 units. A title of
  emoji can now be longer.
- Drafts keep exactly the old behaviour. `DraftRules.EmptyWhitespace` in `PrepareForValidation` empties titles and
  slugs that hold only Unicode whitespace, which the old check rejected. Custom message keys in `lang/*/validation.json`
  were renamed to match the rules (`not_regex`, `present`, `regex`).

## Review findings and fixes

The [M15 review](../evidence/m15-review/findings.md) reported 15 findings. Each is fixed in this milestone, and each
reviewer probe is now a test that fails without its fix (tests in `tests/LaraNet.Tests/ReviewFixesM15Tests.cs` unless
named otherwise; `review/*` cases are in the conformance corpus).

| # | Finding | Fix | Test |
|---|---|---|---|
| C1 | `Precognition-Validate-Only` turned off every rule on API routes, and the action ran | A precognitive request never runs the action, on API, web and Inertia routes, as Laravel's precognition dispatchers do. The rule filter applies only to a request the router has guarded. Parity gap 11 deleted: it was a bug | `C1_ApiRoute_AValidateOnlyHeaderThatMatchesNoRule_NeverRunsTheAction` (`zzz`, empty, `email.*`), `C1_ApiRoute_APassingPrecognitiveRequest_NeverRunsTheAction_OrTheClosure`, `C1_WebAndInertiaRoutes_NeverRunTheAction_ForAnyPrecognitiveRequest`, `C1_RulesAreNotFiltered_UnlessTheRouterGuaranteesNoActionFollows` |
| C2 | Quadratic wildcard expansion and list conversion (7 s for 400 KB) | `OrderedMap` for the rule table and `Explode`; `ValidationArray` with O(1) append (PHP's next free element) and removal by holes; a segment matcher for wildcard keys; linear `validated()`, `exclude_*`, primary attributes, `distinct` and `in_array` (`ValueIndex`); split-free path walks | `C2_TwentyThousandWildcardItems_ValidateInWellUnderASecond`, `C2_TwentyThousandItems_WithDistinctInArrayExcludeAndSometimes_StayLinear`, `C2_ExcludingTwentyThousandListItems_IsLinear`, `C2_ATypedFormWithLargeLists_ConvertsAndValidatesInWellUnderASecond`, `C2_A400KilobyteJsonBody_IsAnsweredInWellUnderASecond`, `C2_AppendFollowsPhpsNextFreeElement`; corpus `review/validated-*`, `review/*exclude*`, `review/distinct-*`, `review/in-array-numeric` |
| M1 | `decimal` ran a backtracking regex on request input (9.9 s for 128 KB) | A linear scan with the regex's accept/reject behaviour. The other regexes on request input are gone too: `alpha*:ascii` and the password rules are scans, the URL rule uses `NonBacktracking`, `Str::is` uses a glob matcher; the hex colour regex is bounded | `M1_Decimal_OnA128KilobyteNumericString_IsLinear`, `M1_Decimal_AcceptsAndRejectsWhatLaravelsRegexDoes` (every string up to length 5 over `1.+-e\n 0`), `M1_OtherBuiltInRules_RunInLinearTimeOnLongInput`, `M1_InArray_OverAWildcardWithManyStars_IsNotPolynomial`; corpus `review/decimal-*` |
| M2 | `regex`/`not_regex` waited 2 s per match, then answered 500 | `NonBacktracking` when the pattern allows it; otherwise a per-match limit (100 ms, then 25 ms after V1-1), after which both rules fail, as Laravel's do when `preg_match` returns false (checked on PHP 8.4.28: `/^(a+)+$/` on 40 `a`s and `!` gives "Backtrack limit exhausted"). One documented difference: on the linear engine `not_regex` gets the true "no match" and passes | `M2_ACatastrophicPattern_AnswersAtOnce_OnTheLinearEngine`, `M2_APatternThatNeedsBacktracking_StopsAtTheLimit_AndFailsAsPregMatchFalseDoes`, `M2_TheLimitIsA422_NotA500_OverHttp`, `M2_EveryItemThatHitsTheLimit_FailsWithItsMessage`; corpus `review/*regex-backtrack-limit*` |
| M3 | The Precognition pattern cache grew without bound, keyed by a header | No cache: header patterns go through a segment matcher | `M3_PrecognitionPatterns_FromRequestHeaders_AreNotCached`, `M3_TheSegmentMatcher_AgreesWithLaravelsRegex` |
| M4 | A form could lose `Rules()`, `Messages()` or `Attributes()` without a diagnostic | LN209 (error) for a member with the name of an `IFormRequest` member that does not implement it, with the expected signature or the hint to relist the interface | `ValidationGeneratorM15Tests.Review_M4_ADerivedRecordsRules_ThatDoNotImplementTheInterface_AreLN209`, `Review_M4_AWrongReturnTypeOrAField_IsLN209_WithTheExpectedSignature`, `Review_M4_RelistingTheInterface_OrOverriding_IsNotLN209` |
| m1 | `unique` passed for an array value | The first flattened scalar, as Laravel's `flattenValue`; `exists` counts distinct values as Laravel does; the EF verifier never converts an array or a file | `PresenceVerifierM15Tests.Review_m1_UniqueOnAnArray_ComparesItsFirstScalar_AsLaravelsQueryBuilderBinds`; corpus `review/unique-array*`, `review/exists-array-duplicates` |
| m2 | `confirmed` always failed with C#'s camelCase names, silently | LN210 (warning) suggests `[JsonPropertyName("x_confirmation")]`; parity difference 1 says so | `ValidationGeneratorM15Tests.Review_m2_ConfirmedWithoutAConfirmationMember_IsLN210` |
| m3 | `exclude_*` and unvalidated fields still reach the action through the typed form | Documented in parity difference 1 and the `exclude_*`, `validated()` and form-request rows: read `request.Validated()` | Documentation |
| m4 | Regex without `u` matched characters, not bytes | Without `u`, the pattern and subject are matched as UTF-8 bytes; bytes 0x80–0xFF are private-use characters, so they have no case and are not word characters; `\x`, octal, `\h` and `\v` follow PCRE's byte tables | `m4_WithoutU_PatternsMatchBytes_AsPcreDoes`, `m4_HighBytes_HaveNoCaseAndAreNotWordCharacters`; corpus `review/regex-bytes-*`, `review/regex-chars-*` |
| m5 | No LN205 on date and GUID members; LN200 suggested only a case change | `Accepts` knows dates and GUIDs; `RuleCatalog.FindNearest` (case, or edit distance up to 2) | `ValidationGeneratorM15Tests.Review_m5_RulesThatNeverPassOnDatesAndGuids_AreLN205`, `Review_m5_LN200_SuggestsTheNearestRule` |
| m6 | The parity docs overstated safety and coverage | The Precognition row, differences 1, 2 and 7, the build-time checks, the counts and `docs/parity/overview.md` row 4 corrected | Documentation |
| n1 | A typical form allocates 7 KB against 64 B | Measured again after C2 (`CreateIssueRequest`, 2,000 runs after warm-up): 6,744 B when it passes, 24,384 B when it fails (was 7,000 and 32,936). Caching the attribute lines saved nothing and was not kept. The pending benchmark reports it | Not a test (no benchmarks in this milestone) |
| n2 | Thin corpus coverage of wildcards and `validated()` on arrays | 63 `review/*` cases: wildcards, `validated()`, `exclude_*`, `sometimes`, `bail`, `distinct`, `in_array`, regex bytes, the backtrack limit, `decimal`, `unique`/`exists` on arrays | `ValidationConformanceM15Tests` |
| n3 | Stale references | `IFormRequest.Rules()` documents LN200–LN210; the conformance test names `ValidationM15Tests` | — |

**Verification 1** (same file) confirmed the 15 fixes, each new test failing when its fix is reverted, and found two
more issues, fixed here:

| # | Finding | Fix | Test |
|---|---|---|---|
| V1-1 (major) | The 100 ms limit per match added up across items and fields: 100 catastrophic items took 10 s, and a 1 MB body about 50 minutes | `RegexBudget`: one 250 ms budget per `Passes()`, shared by every backtracking `regex`, `not_regex` and `url` match; 25 ms per match; a spent budget fails later backtracking matches at once (PHP's `false`), so the answer stays a 422. Documented in parity difference 2 | `RegexBudgetM15Tests.V1_1_HundredsOfCatastrophicItems_ShareOneBudget_AndAllFail` (200 items, backreference and lookahead, `regex` and `not_regex`, under 1 s; 20 s each before), `V1_1_AOneMegabyteBody_OfCatastrophicItems_IsA422_WithinTheBound` (29,412 items; no answer after 20 s before), `V1_1_TheBudgetIsPerRun_AndASpentBudgetFailsEveryLaterBacktrackingMatch`, `V1_1_AnOrdinaryRun_WithAFewBacktrackingMatches_IsUnaffected` |
| V1-2 (nit) | `Precognition.RegisterDispatcher` was public, so a hand-registered handler would be trusted to stop a precognitive request | It accepts only static methods of the generator's `LaraNet.Generated.GeneratedDispatchers` and throws `ArgumentException` otherwise; hidden with `[EditorBrowsable(Never)]` and documented as generated-code only (it stays public because generated code lives in the application's assembly) | `RegexBudgetM15Tests.V1_2_AHandWrittenHandler_CannotBeRegisteredAsAPrecognitionDispatcher`, `V1_2_TheRouterAnswersBeforeAHandWrittenHandler_EvenAfterATryToRegisterIt` |

## Differences from Laravel

The [parity table](../parity/validation.md#differences) lists 10 differences, each covered by a documented conformance
case or a unit test. In short:

1. Rules see the typed form. Missing and `null` are the same. `confirmed` needs `[JsonPropertyName("x_confirmation")]`
   (LN210). The form is not filtered: excluded and unvalidated members still reach the action, so read
   `request.Validated()`.
2. Regex patterns run on .NET. Some PCRE features are rejected, and `\w`/`\p{}` do not match characters outside the BMP.
   Without `u`, patterns match bytes as PCRE does. A catastrophic pattern that the linear engine runs gets its true
   answer, so `not_regex` passes where PCRE's backtrack limit makes Laravel fail it.
3. Dates before year 1 cannot be parsed.
4. `email:dns` and `active_url` check for an address, not MX records.
5. `email:spoof` approximates ICU by script detection.
6. File types come from a signature table, not libmagic.
7. `unique`/`exists` count no rows for a value that cannot be converted, where Laravel throws. An array value is
   compared by its first flattened scalar, as Laravel binds it.
8. `encoding` supports a limited set of encodings.
9. Typed size messages use a flat key: `field.min.string`.
10. There is no TrimStrings or ConvertEmptyStringsToNull middleware.

Left out: `array_keys` (Laravel 13.x only), `Rule::can` (needs M17's gates), named error bags on a web redirect
(`ValidateWithBag` exists and sets `ValidationException.ErrorBag`, but the M9 session flashes one bag), and DNS-based checks in the corpus (they need the network).

## Files outside the new folders

Shared files (small, additive edits):

- `src/LaraNet.Core/Http/FormRequest.cs`: `IFormRequest` default members. `Validate()` is no longer abstract.
  `FormRequest.Validate` calls `FormValidation.Run`.
- `src/LaraNet.Core/Http/QueryBinding.cs`: one call changed to `FormValidation.Run`.
- `src/LaraNet.Core/Localization/LocalizedValidation.cs`: runs `Rules()` first.
- `src/LaraNet.Core/Localization/ValidationMessages.cs`: `RawLine`, `CustomLine`, `AttributeLines`.
- `src/LaraNet.Core/Routing/IRouter.cs`: the route pipeline answers a precognitive request before any handler that is
  not a registered form-request dispatcher (review C1).
- `src/LaraNet.Core/Web/Precognition.cs`: `RegisterDispatcher`, `Guard`/`IsGuarded`, and the filter on the segment
  matcher (review C1, M3).
- `src/LaraNet.Generators/RouteDispatcherGenerator.cs`: every dispatcher intercepts precognitive requests, and a
  module initializer registers the dispatchers (review C1).
- `src/LaraNet.Data/LaraNet.Data.csproj`: `Microsoft.EntityFrameworkCore.Relational` for the relational model.
- `src/LaraNet.Generators/LaraNet.Generators.csproj`: links `RuleCatalog.cs` and `PcreSyntax.cs`.
- `tests/LaraNet.Tests/LaraNet.Tests.csproj`: compiles the issue tracker's `Requests.cs` for `SampleRulesM15Tests`.
- `ROADMAP.md`: the M15 section and status row only.
- `README.md` (the draft validation paragraph), `src/LaraNet.Core/README.md` (a new Validation section, two sentences in
  Form requests), and `docs/parity/overview.md` (row 4, section 4 and the gap-list heading).

Sample code: `samples/IssueTracker.LaraNet/Requests.cs`, `SearchQuery.cs`, the publishing app's request classes,
`HomeController.cs`, `InertiaControllers.cs` (upload), and `lang/{en,pt}/validation.json`.

## Verification

- `taskset -c 0-7,10-31 dotnet build LaraNet.PoC.sln -c Release -m:1 --no-incremental`: 0 warnings, 0 errors.
- `taskset -c 0-7,10-31 dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build`: 2755 tests, 2755 passed, none aborted
  (after the review and Verification 1 fixes, before the rebase onto M17 phase 1). The M15 tests are `ValidationM15Tests`, `FormRulesM15Tests`,
  `ValidationConformanceM15Tests`, `ValidationGeneratorM15Tests`, `PresenceVerifierM15Tests` (PostgreSQL),
  `FormRulesHttpM15Tests`, `SampleRulesM15Tests`, `ReviewFixesM15Tests` and `RegexBudgetM15Tests`.
- `ValidationConformanceM15Tests`: 11,624 of 11,628 cases match Laravel's recording; the other 4 are documented.
- `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib -c dotnet publish tests/LaraNet.Validation.AotProof -c Release -r linux-x64 -p:TrimmerSingleWarn=false -o $OUT`:
  0 warnings, and the binary prints `OK`. The Views, Inertia, Cache, Cache.Redis and Broadcasting proofs also publish
  with 0 warnings and run.
- The issue tracker built from local packages has 0 warnings. Its `contract_check.py` passed all 142 checks before the review; it was not rerun after the review fixes.
- Re-recording needs PHP (`nix shell nixpkgs#php84 nixpkgs#php84Packages.composer`, then
  `conformance/m15-laravel/run-laravel.sh`). The tests never need PHP.

## Still to do

- Run the benchmarks in the roadmap (validation cost per request against the hand-written checks, FluentValidation
  and DataAnnotations) on a quiet machine.
- `Rule.Can` after M17. Named error bags if a redirect needs more than one.

## 2026-12-16 · Benchmarks (macOS)

Evidence: [`docs/evidence/m15-bench/macos/`](../evidence/m15-bench/macos/README.md). Run on an Apple M1 Pro (8P+2E cores,
16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16, Release; workstation GC for BenchmarkDotNet, Server GC for
the hosts), with native Homebrew PostgreSQL 17.12 ([setup](../evidence/backlog-macos/environment.md)). Not comparable
in absolute terms with the Linux results for M9–M11; only the ratios are. macOS cannot pin threads; the runs were
unpinned, as the only busy processes.

**Setup.** `CreateIssueRequest` validated by LaraNet's rules, the hand-written check, FluentValidation and
DataAnnotations (BenchmarkDotNet). The publishing API's policy routes, which `PUT` an `UpdateDraftRequest`, for
`bd4aee7` (M15) against `6babbfb` (before M15), 3 interleaved runs.

| Check | Result |
|---|---|
| Passing request | LaraNet 2,555 ns / 7,568 B; hand-written 2.2 ns / 0 B; FluentValidation 139 ns / 600 B; DataAnnotations 818 ns / 1,840 B |
| Failing request | LaraNet 11,659 ns / 21,408 B; hand-written 43 ns / 280 B; FluentValidation 596 ns / 2,384 B; DataAnnotations 908 ns / 2,544 B |
| HTTP throughput, M15/before | 96.6–99.3% |
| HTTP P99 | 1.137× (owner edit), 1.103× (404), 1.091× (403), 1.054× (401) |
| HTTP allocation | **+6.25 KB per validated request** (200, 403 and 404; the 401 stops before the form) |

**Misses and likely cause.** Allocation is 12× the 512 B threshold, and two P99 medians exceed 1.10×. Each validation
run rebuilds its structures, as review finding n1 described: the rule table snapshot, a clone of the input, the parsed
rules and a `MessageBag` even when nothing fails. A failing request also formats every message through the
translator. The rules are known at build time, so a generated validator per request type with the parsed rules cached
is the likely fix.

**Verdict: revise.** Validation does not stay within the comparison rules against the hand-written checks: +6.25 KB
and up to 1.14× P99 per request, and 18× FluentValidation's time on the same rules.

## 2026-12-17 · P4: validation cost (revise item)

P1 (`4c7ada8`) left a passing `CreateIssueRequest` at 1,720 B and the policy suite's validated `PUT` at about +3.2 KB per
request over the hand-written `Validate()` it replaced (macOS). P4 profiled what was left: allocations by type (the
runtime's allocation events) over `FormValidation.Run`, and bytes per request through the kernel for the same `PUT`
with the rules and with the hand-written check.

**What was left, and why.**

- **The HTTP path never used P1's compiled plan.** Generated dispatchers validate through `LocalizedValidation.Run`,
  which called the dynamic path (`RunRules`): the rule table, its snapshot, the exploded rules and an input clone on
  every request. That was almost all of the +3.3 KB.
- **Closures on every rule.** `ValidateBuiltIn` had lambdas in a few `case` branches (`between`, `max`, `min`,
  `size`, `starts_with`...) that captured its parameters, so the compiler allocated two closure objects on entry for
  every rule run, whatever rule it was (36% of a passing run).
- **`Rules()` itself.** The form's `RuleSet` (its lists, `Rule.In`) is 616 B, built on every call to be compared with
  the plan.
- **On failure:** `Php.Strtr` enumerated its pairs through the interface at every character of the message (a boxed
  enumerator per position, half of the failing bytes); every message went through the whole placeholder pipeline
  even with no placeholder in it (a custom "must be one of: low, normal, high" has a colon), lower-casing three
  copies of the message; `validation.attributes` was flattened into a new dictionary per message; and rule names were
  snake- and studly-cased again for every failure.
- A boxed `0L` per `nullable` check, and a `Validator` object of about 230 B, most of it fields few runs touch.

**What changed.** No rule, message or ordering changed; the conformance recordings and every validation test pass
unchanged.

- `LocalizedValidation.Run` goes through `FormValidation.RunWithRules`, which takes the compiled plan (Precognition's
  `Validate-Only` still takes the dynamic path, as before).
- **Constant rules, decided at build time.** The generator marks a form whose `Rules()` is a `RuleSet` literal of
  compile-time constants: `=> new() { ["key"] = ... }` (or a lone `return`), with constant string keys, and values
  that are constant strings or collection expressions of constant strings and `Rule.In` / `Rule.NotIn` with constant
  arguments. It registers such a form with `constantRules: true`, and once its plan is compiled the runtime uses it
  without calling `Rules()` again. Anything else (a field, even `static readonly`, a call, a condition, a lambda rule,
  more than one statement) keeps the per-request call. This differs from what P1's review rejected (M2): that version
  cached the output of any `Rules()` that did not read instance state, so rules read from a static or an `AsyncLocal`
  (the tenant, the clock) froze. A C# constant cannot change, so calling such a `Rules()` again could only return the
  same rules. An inherited or overriding `Rules()` is never constant for the derived type (the plan is looked up by
  the exact form type), and `RuleSet` and `Rule.In` count only when they are the framework's own types, not
  application types of the same name.
- `ValidateBuiltIn` has no capturing lambdas: size comparisons go through `TrySize`, the list checks through small
  static helpers.
- `Php.Strtr` indexes its pairs. `MakeReplacements` returns a message without a `:letter` placeholder as it is (every
  replacement starts with one; `dimensions`, whose keys come from the rule, keeps the full path); the index and
  position checks compare case-insensitively instead of lower-casing copies; the attribute tokens are static.
- The flattened `validation.custom` and `validation.attributes` lines are cached per translator and locale
  (`Translator.LocaleCache`): only for locales the catalog has, so requests cannot grow it; not at all with a custom
  locale resolver; and `Translator.ClearCaches` drops them. The catalog is immutable, so a new catalog means a new
  translator and a new cache.
- Built-in rule names use the catalog's snake case; `AddFailure` skips `Studly` for a built-in name; `nullable` uses
  the shared `Arr.Missing` sentinel; the rarely used validator state (exclusions, after hooks, custom values,
  fallback messages, the presence verifier and so on) lives in one object made on first use, and a dead field
  (`_initialRules`) is gone.

**Figures** (bytes per operation on one Linux harness, `P4ValidationAllocationTests`; BenchmarkDotNet `ValidationBenchmarks`
under `taskset -c 0-7`, short runs, Linux timings indicative only):

| Check | Before (`87d4303`) | After |
|---|---:|---:|
| `CreateIssueRequest` passing | 630 ns, 1,720 B | **284 ns, 304 B** |
| `CreateIssueRequest` failing | 9,624 ns, 12,216 B | **675 ns, 1,752 B** |
| FluentValidation (same run), passing / failing | 128 ns, 600 B / 551 ns, 2,384 B | 113 ns, 600 B / 522 ns, 2,384 B |
| DataAnnotations (same run), passing / failing | 556 ns, 1,840 B / 1,460 ns, 2,544 B | 498 ns, 1,840 B / 742 ns, 2,544 B |
| Validated `PUT` through the kernel, over the hand-written check | +3,312 B (1,624 → 4,936 B) | **+320 B** (1,624 → 1,944 B) |

Passing validation is now 2.5× FluentValidation's time with half its allocation (was 4.9×); failing is 1.29× its time
with less allocation (was 17×), and slightly faster than DataAnnotations in this run. The HTTP figure is within the 512 B keep criterion;
the 320 B left is the validator itself (about 140 B) and the converted input (about 160 B).

**Tests.** `P4ValidationAllocationTests` (Release only, in the `P1Allocation` collection): passing ≤ 512 B, failing
≤ 3,000 B, and the validated `PUT` within 512 B of the hand-written twin; all three fail on `87d4303` (1,720 B,
12,328 B and +3,312 B). `ValidationConstantRulesP4Tests`: which `Rules()` bodies the generator marks constant and
which it does not; a constant form reuses its plan with the same messages; a varying form still calls `Rules()` every
time and follows a change; rules and after hooks added in `WithValidator` apply on every run without leaking into the
shared plan; the line cache per translator and locale, a locale the catalog lacks (not cached, falls back), and
`ClearCaches`.

**Review.** An independent review tried to fool the generator with adversarial `Rules()` bodies: rule objects
(`Rule.Unique(...)->Ignore($id)`), conditions on fields, the clock or the form, `sometimes`/`required_if`, spreads,
named arguments, interpolation of a non-constant, a member that hides but does not implement `IFormRequest.Rules`,
overrides either way, partial methods, and an application class named `LaraNet.Core.Validation.Rule`. Only the last
one was marked constant: the generator matched `Rule` and `RuleSet` by name, and the compiler prefers an application
type of that name over the imported one, so its `In()` could have returned anything. The generator now also checks
that they come from `LaraNet.Core`. The review also added tests of `Php.Strtr` against PHP's own `strtr` outputs
(longest key first, overlapping keys, empty keys, surrogate pairs). It found no fault in the line cache, the message
fast path or the rest.

**Pending:** the macOS rerun (BenchmarkDotNet and the LoadRunner `policy` suite, paired against `87d4303`) in the next
benchmark round; until then M15 stays "revise".

## 2026-12-17 · P4 benchmarks (macOS)

**Status: kept.** Run on `1966a80`, on the Apple M1 Pro of the earlier rounds (official SDK 10.0.405, runtime 10.0.16,
Release; Server GC hosts). Evidence: [`docs/evidence/p4-bench/macos/`](../evidence/p4-bench/macos/README.md#3-m15-validation).

**Microbenchmark** (`ValidationBenchmarks`, `CreateIssueRequest`):
- Passing: 325 ns and 304 B (after P1: 561 ns, 1,720 B). That is 2.43× FluentValidation's time with 0.51× its
  allocation, and 0.42× DataAnnotations' time.
- Failing: 605 ns and 1,752 B (after P1: 7,117 ns, 12,296 B). That is 1.05× FluentValidation's time with 0.73× its
  allocation, and 0.69× DataAnnotations'.

**HTTP `policy`, `87d4303` → `1966a80`, 3 interleaved pairs:** throughput 99.7–101.3%, P99 0.960–1.050×. The
validated routes allocate 3,057 B (owner edit 200), 2,938 B (403) and 2,941 B (404) less per request. The 401, which
runs no validation, is unchanged. SQL per request is equal.

**Gap left over the hand-written `Validate()`**, chained as the P1 round did it:

| Route | M15 delta | − P1 cut | = after P1 | − P4 cut | = left |
|---|---:|---:|---:|---:|---:|
| Owner edit 200 | +6,283 B | −3,074 | +3,209 | −3,057 | **+152 B** |
| Other author 403 | +6,251 B | −3,029 | +3,222 | −2,938 | **+284 B** |
| Missing post 404 | +6,251 B | −3,021 | +3,230 | −2,941 | **+289 B** |

All three are within 512 B, which matches the Linux harness's +320 B.

**Context: `6babbfb` → `1966a80`.** Three pairs against the original pre-M15 build. They include every unrelated
change since then.
- Throughput was 97.9–98.8% and P99 1.017–1.124×. The 403's 1.124× is the forward runs' median; the reversed run
  gives 0.973×.
- Bytes were +492 to +569 B.
- The excess over the chained gap is drift outside validation: P2 and P3 added 168–334 B on these routes between
  `c1ccb00` and `87d4303`. The 401 route, which runs no validation, also moved (98.6%, P99 1.066×).
- This run is recorded, not used for the verdict.

**Verdict.** Kept: the validation cost per request is now within the rules against the hand-written checks (+152 to
+289 B), and the paired P4 runs show no throughput or P99 cost. What is left is the validator object and the converted
input. This verdict rests on the chained byte gap, because no like-for-like run against the hand-written check
exists: the code before M15 also predates P1–P4 and the later milestones.
