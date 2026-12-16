# M15 validation: independent adversarial review

Reviewed: the uncommitted M15 work in the `m15-validation` worktree, on `main` at `cc74679` (2026-12-15). Every
finding below was reproduced by a probe. The probes ran in a scratch copy of the worktree; no source, test or doc file
in the worktree was changed except this report. The probes are xUnit tests added to the copy and PHP scripts run on the
conformance `vendor/`. They are summarised in each finding so that anyone can re-run them. Timings were taken on this
machine with `taskset -c 0-7,10-31`, in Release unless marked Debug. They are single runs, not benchmarks.

Summary: **2 critical, 4 major, 6 minor, 3 nits.**

| # | Severity | Finding | Verdict |
|---|---|---|---|
| C1 | critical | `Precognition-Validate-Only` turns off every rule on API routes; the action runs with unvalidated input | CONFIRMED |
| C2 | critical | Quadratic wildcard expansion and list conversion: a 400 KB JSON body costs 7 s of CPU (Laravel: 0.63 s for 20,000 items) | CONFIRMED |
| M1 | major | `decimal` runs a backtracking regex with no timeout on attacker input: a 128 KB numeric string costs 9.9 s | CONFIRMED |
| M2 | major | `regex`/`not_regex`: a 2 s timeout per match, then a 500; PCRE stops in about 1 ms | CONFIRMED |
| M3 | major | The Precognition pattern cache grows without bound, keyed by a request header | CONFIRMED |
| M4 | major | A form can lose its `Rules()`, `Messages()` or `Attributes()` without any diagnostic | CONFIRMED |
| m1 | minor | `unique` passes for an array value (it compares the type name); Laravel compares the first element | CONFIRMED |
| m2 | minor | `confirmed` always fails with C#'s default camelCase member names, and nothing warns | CONFIRMED |
| m3 | minor | `exclude_*` and fields without rules still reach the action through the typed form; not documented | CONFIRMED |
| m4 | minor | Undocumented regex differences without `u`: Unicode case folding (U+212A), and characters counted instead of bytes | CONFIRMED |
| m5 | minor | Generator false negatives on date and GUID members; LN200 suggests only a name that differs in case | CONFIRMED |
| m6 | minor | The parity docs overstate safety and coverage (Precognition "the same", row 4 "High") | CONFIRMED |
| n1 | nit | Validating a typical form allocates 7 KB, against 64 B for the check it replaces | CONFIRMED |
| n2 | nit | Thin corpus coverage of wildcards and `validated()` on arrays: some mutations are caught by 1 case | CONFIRMED |
| n3 | nit | Stale references: "LN200-LN219", `ValidationRulesM15Tests` | CONFIRMED |

---

## Critical

### C1. `Precognition-Validate-Only` disables validation on API routes, and the action runs

- **Where:** `src/LaraNet.Core/Validation/FormValidation.cs:69-70` (new in M15), combined with
  `src/LaraNet.Core/Routing/IRouter.cs:51` and `src/LaraNet.Generators/RouteDispatcherGenerator.cs:1243` (M11: only
  web routes intercept a precognitive request).
- **Reproduction:** an API route (no session middleware) with `HandlePrecognitiveRequests`, and a `[FromBody]` form with
  `["email"] = "required|email"`, `["role"] = "required|in:user,editor"` and `["amount"] = "required|integer|between:1,100"`.
  The form type is `RvTransfer` in `ReviewProbesM15.P1`.
  ```
  POST /rv/transfer  {"email":"not-an-email","role":"admin","amount":999999}
    -> 422, three errors
  POST /rv/transfer  Precognition: true, Precognition-Validate-Only: zzz, same body
    -> 200 "ran:RvTransfer { Email = not-an-email, Role = admin, Amount = 999999 }" (controller called once)
  ```
- **Actual:** M15 now filters the rule set by a client-controlled header before validating. On an API route the
  precognitive request is not intercepted, so a filter that matches no rule key makes validation pass, and the
  controller runs with any input. Before M15, `Precognition-Validate-Only` only filtered the errors after full
  validation (`Precognition.Filter`), so invalid input never reached an action. The parity table calls this "the same
  filter", and difference 11 describes a gap ("a request that passes still reaches the action"). It does not mention
  that any client can make a request pass.
- **Expected (Laravel):** `HandlePrecognitiveRequests` swaps in `PrecognitionControllerDispatcher`, whose `dispatch()`
  resolves the parameters (and so runs the form request) and then calls `ensureMethodExists` and returns. The
  controller action is never invoked, on any route. The middleware docs say: *"Precognition allows you to anticipate
  the outcome of a future HTTP request ... without executing the route's controller."*
- **Fix:** make every precognitive request stop before the action, whatever the route type. Emit the `Intercept` check
  in every generated dispatcher, not only `if (webForm)`, and in the `IRouter` pipeline for all routes, not only
  `IsWeb && !formTwin`. As defence in depth, apply `FilterPrecognitiveRules` only when the dispatcher is known to
  intercept afterwards, so a filtered rule set can never be followed by an action. Add an HTTP test for API, web and
  Inertia routes that asserts the controller is never called for a precognitive request, valid or not. Then delete
  difference 11.
- **Verdict:** CONFIRMED. Web and Inertia routes are not affected: the form twin intercepts after binding and
  validation, and other web routes intercept before the action. This was checked by reading the code; it was not
  re-run.

### C2. Quadratic wildcard expansion and list conversion: CPU DoS from a small JSON body

- **Where:**
  - `src/LaraNet.Core/Validation/ValidationArray.cs:57-66`: `Append` scans every key with `long.TryParse` (O(n) per
    append). `FormValidationData.List` calls it for every element of a list member, so the conversion is O(n²).
  - `src/LaraNet.Core/Validation/Validator.cs:528-541` (`MergeRulesInto` uses `results.FindIndex`) and `:421`.
  - `Validator.cs:946-985`: `RuleTable.Append` and `TryGet` scan a list, and run once per expanded key and per
    `HasRule`/`GetRule` call.
  - `Validator.cs:217`: `validated()` runs `keys.Any(...StartsWith)` for every key.
- **Reproduction:**
  - Over HTTP (Release): form `RvBulk(List<RvLine> Lines)` with `["lines"] = "required|array|max:50"` and
    `["lines.*.sku"] = "required|string|max:8"`. A body of `n` items `{"sku":"a","qty":1}` takes:
    - n = 10,000 (200 KB): 422 in **2.7 s**;
    - n = 20,000 (400 KB): 422 in **7.0 s**.

    The `max:50` the developer wrote does not help, because the expansion runs before any rule.
  - Directly (Debug), `items.*.id` and `items.*.name` with plain rules over a list of objects:
    - n = 5,000: 4.4 s;
    - n = 20,000: **70.7 s**.
  - The conversion alone (Release), `FormValidationData.List` of `n` ints, which is what a `List<int>` member gets
    from a body like `[0,0,0,...]`:
    - n = 10,000: 0.35 s;
    - n = 40,000: 4.3 s;
    - n = 80,000 (about 160 KB of JSON): **18.4 s**.
- **Actual vs Laravel:** Laravel 12.77 under PHP 8.4, on the same data and rules (`bench.php` on the conformance
  vendor directory):
  - 5,000 items: **169 ms**;
  - 20,000 items: **630 ms** (941 ms with `distinct`).

  Laravel's `explodeWildcardRules` and `Validator::$rules` are hash maps, and PHP's `$array[] = $v` is O(1). LaraNet
  takes about 110 times longer at 20,000 items, and the gap grows with n². Kestrel's default 30 MB body limit allows
  millions of items. The cost is paid before any rule can reject the input.
- **Fix:**
  - `ValidationArray.Append`: keep a `_nextIndex` field (PHP's `nNextFreeElement`), updated in `Set` when a key is an
    integer, so `Append` is O(1).
  - `Explode`/`MergeRulesInto`: index `results` by key with a `Dictionary<string,int>` next to the list, which keeps
    the order.
  - `RuleTable`: an ordered dictionary.
  - `Validated()`: build a prefix set once (or sort the keys) instead of calling `keys.Any` per key.
  - Add a regression test such as "20,000 wildcard items validate in under 1 s", run as a unit test, not a benchmark.
- **Verdict:** CONFIRMED.

## Major

### M1. `decimal` runs a backtracking regex with no timeout on attacker input

- **Where:** `src/LaraNet.Core/Validation/Validator.Rules.cs:546`:
  `Regex.Match(Php.ToString(value), @"^[+-]?\d*\.?(\d*)$")`, with no timeout. `Php.IsNumeric` accepts
  `111…1e1`, and the anchor `$` then fails at `e`, after O(n²) backtracking.
- **Reproduction:** `["x"] = "decimal:2"` with `x = new string('1', n) + "e1"` (`ReviewProbesDosM15.D2`):

  | n | Time |
  |---:|---:|
  | 32,000 | 0.87 s (Debug) |
  | 64,000 | 2.5 s |
  | 128,000 (a 128 KB string) | **9.9 s** |

- **Expected (Laravel):** the same cases take **0 ms** (`bench.php`): PCRE's auto-possessification and backtrack limit
  end the match at once, and `validateDecimal` returns false.
- **Fix:** decide with a hand-written scan, not a regex. It only needs to find the optional sign, the digits, one
  optional `.` and the count of fraction digits, and fail on anything else. At the least, give the regex a timeout and
  make it atomic (`^[+-]?\d*+\.?(\d*+)$` is not .NET syntax: use `(?>\d*)`). Look for the other fixed regexes with no
  timeout that run on input, such as `Validator.Rules.cs:800` and `:952`. Those take developer parameters today.
- **Verdict:** CONFIRMED.

### M2. `regex`/`not_regex`: a 2 s timeout per match, then a 500, where PCRE fails in about 1 ms

- **Where:** `src/LaraNet.Core/Validation/Internal/PcreRegex.cs:18` (`TimeSpan.FromSeconds(2)`), and
  `Validator.Rules.cs:252-254`, which lets `RegexMatchTimeoutException` escape.
- **Reproduction:** `["code"] = "nullable|regex:/^(a+)+$/"` with `code = "aaaa…a!"` (40 a's):
  - over HTTP: **500 `{"error":"Internal Server Error"}` after 2,012 ms** (`ReviewProbesM15.P3`);
  - directly, `regex` and `not_regex` each take 2,000 ms and throw `RegexMatchTimeoutException`.

  With `items.*`, each request pays 2 s (the first timeout aborts the rest).
- **Expected (Laravel):** the same input answers in **1 ms** with a normal validation failure (`bench.php`:
  `regex => false`). PCRE's `pcre.backtrack_limit` (1,000,000) makes `preg_match` return `false`, and
  `validateRegex` returns `preg_match(...) > 0`, which is false. The parity table does not mention the timeout. The
  vulnerable pattern is written by the developer, but the same app is safe on Laravel and exploitable on LaraNet.
- **Fix:**
  - Use a much smaller timeout (for example 50 to 100 ms; PCRE's limit corresponds to a few milliseconds).
  - Catch `RegexMatchTimeoutException` and map it to Laravel's result for `preg_match === false`: `regex` fails. For
    `not_regex`, Laravel's `preg_match(...) < 1` is true on an error; failing closed is safer, and should be documented.
  - Consider `RegexOptions.NonBacktracking` for patterns that need no backreferences or lookarounds.
  - Document the difference in parity difference 2.
- **Verdict:** CONFIRMED.

### M3. The Precognition pattern cache grows without bound, keyed by a request header

- **Where:** `src/LaraNet.Core/Validation/FormValidation.cs:27` and `:89-90`: a static
  `ConcurrentDictionary<string, Regex>` keyed by each comma-separated segment of `Precognition-Validate-Only`, never
  evicted.
- **Reproduction:** 20,000 precognitive requests whose header is `f{i},g{i}` (`ReviewProbesM15.P4`). The cache goes from
  **0 to 40,000 Regex instances**, and the managed heap grows by **53 MB**. Memory grows by about 2.6 KB per distinct
  segment, for as long as the process runs.
- **Expected (Laravel):** `shouldValidatePrecognitiveAttribute` builds the regex per request (PCRE's own cache is
  bounded at 4,096 entries).
- **Fix:** do not cache patterns that come from requests. Match `*` segment by segment without a regex: split the
  pattern and the key on `.`, and treat `*` as one non-empty segment. If a cache stays, bound it. `Precognition.Filter`
  (`Precognition.cs:66`) already builds its patterns per request, without a cache.
- **Verdict:** CONFIRMED.

### M4. A form can lose its `Rules()`, `Messages()` or `Attributes()` without any diagnostic

- **Where:** these are default interface members (`src/LaraNet.Core/Http/FormRequest.cs:161-191`). The generator
  returns early without reporting (`src/LaraNet.Generators/Validation/ValidationGenerator.cs:137-138`) when the
  implementation it finds is the interface default.
- **Reproduction** (`ReviewProbesM15.P5`, and a build of the copy showed no LN or CS warning):
  - `record RvBase(string Name) : IFormRequest { public Dictionary<string,string[]>? Validate() => null; }` and
    `record RvDerived(string Name) : RvBase(Name) { public RuleSet Rules() => new() { ["name"] = "required|email" }; }`.
    A POST of `{"name":"not-an-email"}` gives **200 "ran:not-an-email"**. `RvDerived.Rules()` does not implement
    `IFormRequest.Rules` because the base type's interface mapping wins, so validation is skipped. The sample code only
    avoids this because `CreateDraftRequest` and `UpdateDraftRequest` list `IFormRequest` again.
  - `public Dictionary<string,string> Messages()` (not `IReadOnlyDictionary<…>?`) is a different method, so the custom
    message is ignored: the answer is "The name field must be a valid email address.", not `CUSTOM`. The same applies
    to `Attributes()`, and to `public bool StopOnFirstFailure = true;` written as a field.
- **Actual vs expected:** in Laravel, `rules()` and `messages()` are overridden methods of a base class, so a subclass or
  a different return type still takes effect. Here, the shape of a declaration decides silently whether validation
  runs. Requests written before M15, which only override `Validate()`, keep working; that was checked.
- **Fix:** in the generator, report a new diagnostic (LN209, error) when a type implementing `IFormRequest` declares a
  member named `Rules`, `Messages`, `Attributes`, `StopOnFirstFailure`, `PrepareForValidation` or `WithValidator` that
  is not the implementation of the interface member. Suggest listing `IFormRequest` again, or the correct signature.
- **Verdict:** CONFIRMED.

## Minor

### m1. `unique` passes for an array value (it compares the type name)

- **Where:** `src/LaraNet.Data/Validation/EfPresenceVerifier.cs:239-245`: a `ValidationArray` is converted with
  `value.ToString()`, which gives `"LaraNet.Core.Validation.ValidationArray"`. `Validator.Rules.cs:937` passes the value
  as it is.
- **Reproduction:** run on PostgreSQL in the tests' own temporary schema (`RvPresenceProbes`):
  `{"slug":["hello-laranet"]}` with `unique:posts,slug` **passes**, although `hello-laranet` exists. `{"slug":{"a":"hello-laranet"}}`
  passes too.
- **Expected (Laravel):** `Builder::where` binds `flattenValue($value)`, which is `head(Arr::flatten($value))`, so it
  compares `hello-laranet` and the rule fails. Typed `string` members cannot receive an array, but `Validator.Make` over
  `FromJson`/`FromForm` (`slug[]=…`), `JsonElement` members, and rules without `string` can.
- **Fix:** in `ValidateUnique` (and `exists` for nested arrays), use Laravel's first flattened scalar. In the verifier,
  never call `ToString()` on a `ValidationArray` or a `ValidationFile`: treat them as "cannot convert". SQL injection was
  checked separately: identifiers are quoted part by part, and values are always parameters.
- **Verdict:** CONFIRMED.

### m2. `confirmed` always fails with C#'s default member names, and nothing warns

- **Where:** `confirmed` reads `{attribute}_confirmation`, but the typed form is converted with camelCase names
  (`FormValidation.cs`, generator `JsonName`). A member `PasswordConfirmation` becomes `passwordConfirmation`. The
  generator does not check the implied field (LN206 covers field parameters only).
- **Reproduction:** `record RvSignup(string Password, string PasswordConfirmation)` with `["password"] = "required|confirmed"`
  (`ReviewProbesM15.P5`):
  - `{"password":"secret","passwordConfirmation":"secret"}` gives 422 "The password field confirmation does not match.";
  - `{"password":"secret","password_confirmation":"secret"}` also gives 422.
- **Expected:** with Laravel's conventions, the first form passes. A Laravel developer porting a form hits this at once,
  and it fails closed.
- **Fix:** LN206 (or a new code) for `confirmed` (and `confirmed:x`) when the form has no member whose JSON name is
  `{attribute}_confirmation`, suggesting `[JsonPropertyName("password_confirmation")]`. Document this in difference 1.
- **Verdict:** CONFIRMED.

### m3. `exclude_*` and fields without rules still reach the action through the typed form

- **Where:** the design described in difference 1; the parity row for `exclude_*` says "Excluded attributes leave
  `validated()`".
- **Reproduction:** `record RvExclude(string Role, bool Admin)` with `["admin"] = "exclude_unless:role,admin|boolean"`.
  `{"role":"user","admin":true}` gives **`form.Admin=True validated=role`** (`ReviewProbesM15.P5`). `request.Validated()`
  is correct, but the action's `form` still carries the excluded value, and every member without a rule.
- **Expected (Laravel):** the documented pattern is `$request->validated()` and `safe()`, which never contain excluded or
  unvalidated keys. An app ported as-is that reads `form.Admin` loses that guarantee: this is mass assignment through
  the DTO.
- **Fix:** document in difference 1 and in the `exclude_*` and `validated()` rows that the bound form is not filtered,
  and that `request.Validated()`/`Safe()` must be used for data that must be validated. Optionally, add an analyzer
  warning for a form member that no rule key covers.
- **Verdict:** CONFIRMED.

### m4. Undocumented regex differences without the `u` modifier

- **Where:** `src/LaraNet.Core/Validation/PcreSyntax.cs:78` (`IgnoreCase` under `CultureInvariant`), and the converter
  maps `.` and classes to UTF-16 characters, while PCRE without `u` matches bytes.
- **Reproduction:** run on both Laravel (`re.php`) and LaraNet (`ReviewProbesDosM15.R1`):

  | Rule | Value | Laravel | LaraNet |
  |---|---|---|---|
  | `regex:/^[a-z]+$/i` | `K` (U+212A, the Kelvin sign) | false | **true** |
  | `regex:/^.{1,5}$/` | `ééé` (6 bytes) | false | **true** |
  | `regex:/^[^a-z]$/` | `é` | false | **true** |

- **Impact:** an allow-list pattern without `u` (`/^[a-z0-9_]+$/i` for user names) accepts non-ASCII look-alikes on
  LaraNet. Length bounds written with `.` differ for any non-ASCII text.
- **Fix:** without `u`, expand letters under `i` to explicit ASCII pairs (`[a-z]` with `i` becomes `[a-zA-Z]`, which
  turns off culture case equivalence), or use `RegexOptions.ECMAScript` where possible. Document the byte-versus-character
  difference in difference 2, and add these cases to the corpus as documented differences.
- **Verdict:** CONFIRMED.

### m5. Generator false negatives, and an LN200 suggestion that is narrower than documented

- **Where:** `src/LaraNet.Generators/Validation/ValidationGenerator.cs:745-760` (`Accepts`), and
  `RuleCatalog.FindIgnoringCase` (`RuleCatalog.cs:107`).
- **Reproduction:** a build of the scratch copy with
  `RvGenForm(string Name, DateTime When, Guid Id, …)`:
  - `["when"] = "numeric|alpha"` and `["id"] = "email"` report nothing, but always fail: a date is sent as an ISO
    string, which is never numeric or alpha, and a GUID is never an e-mail.
  - `"requird"` gives LN200 without "did you mean 'required'". The README says "with the nearest name", and the parity
    table says "suggests a near name", but only a name that differs in case is suggested.
  - Correct findings in the same build: LN201 (`between:1`), LN202 (`max:max:10`), LN203 (`tags.x`, an unknown key),
    LN204 (`meta.*.x` inside a string), LN206 (`required_with:nope`). Constants (`"…|" + Max`) are checked, and
    interpolation is skipped silently, as documented.
- **Fix:** in `Accepts`, treat `Kind.Date` as failing `Numeric`, `Integer`, `Decimal`, `Alpha*`, `Email`, `Url`, `Uuid`
  and `Ulid`, and `Kind.Guid` as failing everything but `Uuid`, `String` and `Alpha_num/dash`-like checks. Use an edit
  distance (≤ 2) for the LN200 suggestion, or change the docs.
- **Verdict:** CONFIRMED.

### m6. The parity docs overstate safety and coverage

- **Where:** `docs/validation/parity.md:220` ("The same filter on the rule keys") and difference 11;
  `docs/parity/overview.md` row 4 ("High | S", gaps limited to `array_keys`, `Rule::can` and named error bags).
- **Problem:** the Precognition row reads as safe parity, but on API routes it is a validation bypass (C1). Row 4's gap
  list leaves out the API Precognition behaviour, the typed-form semantics (m3), and the DoS differences from Laravel
  (C2, M1, M2), all of which a Laravel developer would hit. The rule rows marked `Yes` are accurate as to behaviour
  measured by the corpus. 11,562 of 11,565 matches was reproduced (see "Checked and sound").
- **Fix:** after fixing C1, C2 and M1 to M3, keep the rating. Until then, list them as gaps, and correct the Precognition
  row.
- **Verdict:** CONFIRMED.

## Nits

### n1. Allocations

Validating `CreateIssueRequest` (a typical three-field form; Release, `GC.GetAllocatedBytesForCurrentThread` over
2,000 runs after warm-up) allocates **7,000 bytes** when it passes and **32,936 bytes** when it fails. The hand-written
`IssueRules.ValidateCreate` it replaces allocates **64 bytes**. Most of this is per-run setup: `RuleTable` snapshots,
`ValidationArray` clones, the `List`s in `Explode`, and `MessageBag`. That is acceptable for a port, but worth a look
once C2's data structures change. The pending roadmap benchmark should report it. This is not a benchmark.

### n2. Thin corpus coverage of wildcards and `validated()` on arrays

All 9 mutations made in a scratch copy were caught by `ValidationConformanceM15Tests`:

| Mutation | Undocumented differences reported |
|---|---:|
| `max` strict | 27 |
| `bail` ignored | 3 |
| `nullable` ignored | 10 |
| whitespace strings not empty | 46 |
| `validated()` keeps unvalidated array keys | **1** |
| `same` loose | 12 |
| underscores kept in attribute names | 8 |
| ULID first-character check removed | **1** |
| `sometimes` ignored | **2** |

The corpus has only 39 `wild/*` cases, 4 with nested wildcards, and 6 with `required` on an empty array. Add cases for
`validated()` with `array` plus nested rules, nested wildcards with `exclude_*`, and `sometimes` and `bail` under
wildcards.

### n3. Stale references

- `src/LaraNet.Core/Http/FormRequest.cs:20` says "LN200-LN219". LN209 to LN219 are reserved but not implemented.
- `tests/LaraNet.Tests/ValidationConformanceM15Tests.cs:73` names `ValidationRulesM15Tests`, which does not exist:
  `current_password` is tested in `ValidationM15Tests`.

---

## Checked and sound

- **Recording reproducibility.** A fresh `composer install` from the committed `composer.lock` (60 packages,
  `illuminate/*` v12.77.0), then `run-laravel.sh` under `nix shell nixpkgs#php84 nixpkgs#php84Packages.composer`
  (PHP 8.4.28, tzdata 2026.6), wrote `recorded/laravel.json` with 11,565 cases, **byte-identical** (`cmp`) to the
  committed file.
- **Conformance test validity.** 9 of 9 mutations were detected (n2). `documented-differences.json` has 3 anchored
  patterns, each matching exactly the case it names. The test fails on stale entries too.
- **The 3 documented differences** are real and not avoidable on .NET: `\w` outside the BMP; year 0, which
  `DateTimeOffset` cannot represent; and flat typed size messages, because C# dictionaries do not nest. Of the 11
  parity gaps, number 11 is more serious than stated (C1), and number 2 is incomplete (M2, m4). The others are as
  described.
- **SQL injection in `unique`/`exists`.** Table, schema and column names go through `QuoteIdentifier`, part by part,
  with `"` doubled and NUL rejected. Values, ignore ids and extra `where` values are always `DbParameter`s. The existing
  hostile-name test passes, and a hostile table name throws `PostgresException` without running SQL.
- **File rules.** `dimensions` reads only the header bytes (the first 64 KB; nothing is decompressed), so there is no
  decompression bomb. The MIME type is read from the first 8 KB. `mimes`, `mimetypes` and `extensions` block PHP
  extensions as Laravel's `shouldBlockPhpUpload` does. `image` excludes SVG unless `allow_svg` is given. Only
  `encoding` reads the whole upload, as Laravel's `file_get_contents` does.
- **Size rules on huge numbers.** A numeric string of 3,000,000 digits with `max:10` takes 1.7 s (Laravel: 17 ms; minor,
  bounded by the body size). `1e99999`, `multiple_of` with huge exponents, `gt` against `1e-99999`, `digits_between`
  and `integer|between` on 1,000,000 digits each take 3 to 262 ms. `BigNumber` caps scales at 100,000.
- **E-mail regexes.** `email`, `email:filter` and `email:rfc,filter_unicode` on a crafted 240-character domain each
  take 1 ms or less. The 320-byte cap applies before the regex.
- **`exclude_*`, `validated()` and `safe()`** at the validator level remove excluded keys, and drop array keys without
  rules (conformance and the P5 probe: `validated=role`).
- **Precognition on web and Inertia routes.** The form twin intercepts after binding and validation, and other web
  routes intercept before the action. The filter matches Laravel's `shouldValidatePrecognitiveAttribute`
  (`preg_quote`, then `*` becomes `[^.]+`).
- **Existing requests.** A request that only implements `Validate()` (directly, explicitly, or through
  `ILocalizedFormRequest`) still validates: `Rules()` is null, so `FormValidation.Run` falls back to the hand-written
  check. A `Validate()` next to `Rules()` runs as an after hook, and its errors are appended.
- **Sample migrations.** `SampleRulesM15Tests` compares the old and new errors over grids, in English and Portuguese.
  The behaviour changes are listed in the decision record (login `email`, locale `required`, a 0-byte upload, issue
  title code points), and the drafts keep the old results. The upload controller still answers with the
  `custom.attachment.required` line.
- **M14 reuse.** Message lines, custom lines and attribute names come from `ValidationMessages`
  (`RawLine`, `CustomLine`, `AttributeLines`). Only Laravel's per-rule replacers are new, and M14 had none of them.
- **AOT.** `dotnet publish tests/LaraNet.Validation.AotProof -c Release -r linux-x64` (nix clang, lld and zlib)
  produced 0 warnings, and the binary printed `OK: …` and exited 0.
- **Generator literals.** LN200, LN201, LN202, LN203, LN204 and LN206 fire as documented on literal and constant rule
  strings (m5 build).

## Verification 1

Verified: 2026-12-15, on the uncommitted fix diff in the `m15-validation` worktree, on `origin/main` `2d22374`.
Every probe ran in a fresh scratch copy of the worktree (with the worktree's `src/PoC.App/node_modules` linked
in), in Release, with `taskset -c 0-7,10-31`. Nothing in the worktree was changed except this section.

**Verdict: FAIL, on one new major finding (V1-1, the part of M2 that remains).** The 15 original findings are all
verified as fixed or addressed. One nit is new.

### The original reproductions, rerun

| # | Reproduction rerun | Before | Now | Status |
|---|---|---|---|---|
| C1 | API route with Precognition, `Validate-Only: zzz`, invalid body | 200, controller ran | **204, controller not called**; a valid precognitive body also gives 204 and 0 calls | Fixed |
| C2 | 20,000 wildcard items over HTTP (400 KB) | 7.0 s | **232 ms** | Fixed |
| C2 | `items.*.id` with 20,000 items, directly | 70.7 s (Debug) | **141 ms** (340 ms with `distinct`) | Fixed |
| C2 | `FormValidationData.List` of 80,000 ints | 18.4 s | **17 ms** | Fixed |
| M1 | `decimal:2` on a 128 KB string | 9.9 s | **0 ms** | Fixed |
| M2 | `regex:/^(a+)+$/` on 40 a's and `!`, over HTTP | 500 after 2,012 ms | **422 in 0 ms**, on the linear engine | Fixed (see V1-1 for patterns that need backtracking) |
| M3 | 20,000 precognitive requests with distinct headers | +40,000 Regex, +53 MB | The cache is gone (`FilterPrecognitiveRules` uses `WildcardKey`, a segment matcher with no allocation per pattern) | Fixed |
| M4 | `RvDerived`, `Messages()` returning `Dictionary`, `StopOnFirstFailure` as a field | Silent | **LN209 error** on all three, with the right hint | Fixed |
| m1 | `unique:posts,slug` on `["hello-laranet"]` and `{"a":"hello-laranet"}` (PostgreSQL) | passes | **fails**, as in Laravel | Fixed |
| m2 | `confirmed` with a `PasswordConfirmation` member | silent | **LN210 warning**, suggesting `[JsonPropertyName("password_confirmation")]` | Fixed (still fails closed at run time, as documented) |
| m3 | `exclude_unless`, then `form.Admin` | the typed form keeps the value | Unchanged by design; now documented in difference 1 and in the `exclude_*`, `validated()` and form-request rows | Addressed |
| m4 | `/^[a-z]+$/i` on U+212A, `/^.{1,5}$/` on `ééé`, `/^[^a-z]$/` on `é` | true, true, true | **false, false, false**, as in Laravel | Fixed |
| m5 | `numeric` and `alpha` on a `DateTime`, `email` on a `Guid`, `requird`, `emial` | silent | **LN205** on all three. LN200 suggests `required` and `email`. `date`, `string` and `uuid` on the same members give no false positive | Fixed |
| m6 | The Precognition row and overview row 4 | overstated | Corrected: every route type is covered, the filter applies only to guarded requests, and row 4 lists the typed-form and regex caveats | Fixed |
| n1 | Allocations of `CreateIssueRequest` | 7,000 B (passes) / 32,936 B (fails) | 7,608 B / 33,624 B in my harness; the decision record measures 6,744 B / 24,384 B. Deferred to the pending benchmark | Addressed (deferred, as a nit allows) |
| n2 | Thin corpus | `validated()` keeping array keys caught by 1 case, `sometimes` by 2, `bail` by 3 | Now 5, 3 and 4 (ULID still 1). The corpus has 63 `review/*` cases | Fixed |
| n3 | Stale references | — | LN200-LN210 in `FormRequest.cs`; `ValidationRulesM15Tests` is gone | Fixed |

### Each new test fails without its fix

I reverted one fix at a time in the scratch copy and ran `ReviewFixesM15Tests` and `PresenceVerifierM15Tests`.

| Fix reverted | Tests that failed |
|---|---|
| C1: intercept only in web-form dispatchers (`if (webForm)`) | 4: `C1_ApiRoute_AValidateOnlyHeaderThatMatchesNoRule_NeverRunsTheAction` (3 cases) and `C1_ApiRoute_APassingPrecognitiveRequest_NeverRunsTheAction_OrTheClosure` |
| C1: filter on `IsPrecognitive` instead of `IsGuarded` | `C1_RulesAreNotFiltered_UnlessTheRouterGuaranteesNoActionFollows` |
| C2: `Append` scans every key again | `C2_AppendFollowsPhpsNextFreeElement`, `C2_ATypedFormWithLargeLists_…`, `C2_A400KilobyteJsonBody_…` |
| M1: `decimal` back to the regex | `M1_Decimal_OnA128KilobyteNumericString_IsLinear` |
| M2: no `NonBacktracking` | The run hung on the catastrophic test (that branch has no timeout) and was killed: caught |
| m4: subject not converted to bytes | 10 cases of `m4_WithoutU_PatternsMatchBytes_AsPcreDoes` and `m4_HighBytes_HaveNoCaseAndAreNotWordCharacters` |
| m1: no first-scalar flattening | `Review_m1_UniqueOnAnArray_ComparesItsFirstScalar_AsLaravelsQueryBuilderBinds` |

M3, M4, m2 and m5 are covered by tests I read but did not revert. I confirmed them with my own probes above.

### C1: trying to get any route to run its action on a precognitive request

- **Route types.** All of these answer 204 or 422 and never call the controller (`ReviewFixesM15Tests` and my P1
  probe):
  - API routes with a generated dispatcher, with `Validate-Only` set to `zzz`, empty or `email.*`, or absent;
  - web routes and Inertia routes, through a real Kestrel host with a session, XSRF and `X-Inertia`;
  - closure routes on API and web.
- **How it works.** `RouteEndpoint` uses only two terminal paths:
  - the handler is a static method registered by the generated module initializer (`InterceptsItself`): the router
    marks the request as guarded, and the dispatcher's only call site, `controller.{Method}(…)`
    (`RouteDispatcherGenerator.cs:1248`), comes after the unconditional `Precognition.Intercept`;
  - otherwise: `Intercept` answers before the handler runs.

  The web-form twins are registered as well. `HttpKernel` runs only `Endpoint.Pipeline` (lines 143, 172 and 179,
  including method spoofing). A lambda that wraps a dispatcher has a non-null `Target`, so it falls back to the
  answer-first path, which is safe.
- **Groups and middleware order.** The mark is set only by `HandlePrecognitiveRequests` and read in the terminal
  delegate, after every route middleware, so its place in a group or chain cannot let the action run. Registered
  globally, the result is the same.
- **The `Precognition` header without the middleware.** The request is not precognitive: the action runs normally, and
  rules are not filtered (`IsGuarded` is false). This is Laravel's behaviour, because the header means nothing without
  the middleware.
- **Unusual `Validate-Only` values.** Empty, `*`, `*.*`, `items.*`, values with a trailing comma, and 40,000 distinct
  values: `WildcardKey` uses Laravel's `[^.]+`, matching segment by segment with one backtrack point, which is exact
  for this pattern language and linear. Matching more or fewer rules can only change which errors a 422 shows, because
  no action follows a filtered rule set.
- **Remaining parity gap (documented, not a defect).** A closure route, or any handler that is not generated, answers
  204 without validating, where Laravel's `PrecognitionCallableDispatcher` resolves the closure's form request.

### C2/M1: other input shapes

All were measured directly in Release, against Laravel 12.77 on PHP 8.4.28 for the same input:

| Shape | LaraNet | Laravel |
|---|---:|---:|
| 20,000 items, every rule failing (40,000 messages) | 331 ms | 1,001 ms |
| The same with custom wildcard messages and attributes | 143 ms | — |
| `distinct:ignore_case` over 20,000 values | 148 ms | 674 ms |
| `distinct:strict` over 20,000 values | 22 ms | — |
| A map with 20,000 sparse keys and `meta.*` | 66 ms | — |
| A sparse list (keys ×1000) with `distinct` | 55 ms | — |
| `Rule.ForEach` over 20,000 items | 78 ms | — |
| `required_with`/`prohibits` with wildcard parameters | 79 ms | — |
| `required_with`, `in_array` and `same` on `list.*` across 3,000 × 3,000 | 3 to 6 ms | — |
| Nested `a.*.b.*.c` with `distinct`, 300 × 300 (90,000 errors) | 816 ms | 3,104 ms |
| Nesting 2,000 levels deep with `x.*.*` | 5 ms | — |
| Over HTTP: a 1.45 MB body of 50,000 items, all failing, answered with 50,000 errors | 1,048 ms | — |

Everything I found is linear and faster than Laravel. One earlier note stands as minor and bounded by the body size: a
numeric string of 3,000,000 digits with `max:10` takes 1.7 s.

### M2: regex limits

- **Hostile patterns from rules.** Patterns come only from rule strings, which developers write. Building the regex for
  `/^(?:a{1,1000}){1,1000}$/` and `/^(?:.{0,500}x){20}$/` on the linear engine took 0 ms, and matching 10,000
  characters was immediate. I found no slow construction.
- **No path to a 500.** A timeout returns `null`, which is PHP's `false`, and fails both rules. An invalid pattern
  throws `InvalidOperationException` (a 500), as Laravel's `ErrorException` does. That is unchanged and is caught at
  build time by LN202.

#### V1-1 (major, new, CONFIRMED): the 100 ms limit adds up across items and fields

- **Where:** `src/LaraNet.Core/Validation/Internal/PcreRegex.cs` (`MatchTimeout` is 100 ms, per call), together with
  "every item that hits the limit fails with its message" (`M2_EveryItemThatHitsTheLimit_FailsWithItsMessage`).
- **Reproduction (Release):** `items.*` with a pattern that needs backtracking, on items of 30 a's and `!`:

  | Pattern | 1 item | 20 items | 100 items |
  |---|---:|---:|---:|
  | `regex:/^(a+)+\1$/` (backreference) | 104 ms | 2,000 ms | **10,001 ms** |
  | `regex:/^(?=(a+)+$)/` (lookahead) | 99 ms | 1,998 ms | **9,999 ms** |

  Twenty plain fields, each with `regex` and `not_regex` on such a pattern, take **3,999 ms**. A 1 MB body holds about
  30,000 such items, which is about 50 minutes of CPU for one request. Before the fix, the first timeout aborted the
  request, so the cost was capped at 2 s.
- **Laravel, the same input:**
  - 2,000 items with the backreference pattern: **4,603 ms**;
  - 2,000 items with the lookahead pattern: 3,932 ms.

  That is about 2.3 ms per item, because PCRE's `backtrack_limit` counts steps. LaraNet costs about 43 times more per
  item, and has no limit per request.
- **Precondition:** a developer-written pattern that cannot run on `NonBacktracking` (lookaround, backreference,
  atomic group or possessive quantifier) and that is catastrophic on some input. This is the same precondition as the
  original M2, which this follows.
- **Fix:** add a regex time budget per validation run, shared by every backtracking match of one `Passes()` (for
  example 100 to 200 ms in total). Once it is spent, later backtracking matches return PHP's `false` at once, without
  running. Also lower the limit per match to about the cost of PCRE's 1,000,000 steps (a few milliseconds). Add a test
  such as "100 items over a catastrophic lookahead pattern answer in under 500 ms".

### m4: byte mode and private-use characters

There is no collision. Every non-ASCII character of the subject, including a private-use character such as U+E080,
is converted to its UTF-8 bytes first. Every byte from 0x80 to 0xFF becomes U+E080 to U+E0FF. A converted subject
therefore holds only ASCII and that range: a raw private-use character from the user can never reach the matcher. The
pattern goes through the same conversion.

| Case (in byte mode) | Result |
|---|---|
| `/\x{E080}/` | Rejected (throws), as PCRE does ("code point value … too large") |
| A literal U+E080 in the pattern, against `\u0080` | false, as in PHP |
| A literal range U+E080 to U+E0FF, against `é` | true, as in PHP |

17 byte-mode cases agree with PHP 8.4.28, including `\p{L}`, `[\x{80}-\x{FF}]`, `/é/i`, `\w`, `[[:alpha:]]`,
`.` on U+E080, `\xC3\xA9`, `\W`, `\b`, `\S` and `[^a]` with `i`.

### LN209 and LN210

- **No false positives in the solution.** The Release build of the solution, which includes the sample forms
  (`CreateDraftRequest` and `UpdateDraftRequest` list `IFormRequest` again, and the issue tracker's `Requests.cs` and
  `SearchQuery.cs` are compiled into the tests), gives **0 warnings and 0 errors**.
- **No false positives on valid shapes.** I tried these:
  - an overload `Messages(string)`;
  - a static `Rules(int)`;
  - explicit interface implementations;
  - an abstract `Rules()` overridden in a derived record;
  - a `virtual` `Rules()` overridden in a derived record;
  - a derived record that lists `IFormRequest` again;
  - a class that is not a form request;
  - `confirmed` with `[JsonPropertyName("password_confirmation")]`.

  None was reported. Properties named `Attributes`, `Messages` or `Rules` are not flagged, because the check compares
  the kind and arity of methods.

### New nit

- **V1-2 (nit):** `Precognition.RegisterDispatcher` is public. Registering any hand-written static handler with it
  makes the router trust that handler to intercept, so the action would run on a precognitive request. Make it
  `[EditorBrowsable(Never)]`, and say in its documentation that only generated code may call it (or make it internal,
  reached by an assembly attribute).

### Reruns

- **Release build** of `LaraNet.PoC.sln`: 0 warnings, 0 errors.
- **Full suite** (`dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build`): **2,746 passed, 0 failed, 2,746 total,
  nothing aborted** (1 min 12 s).
  - A first run without `node_modules` failed the 6 Node-based tests (vue-tsc and pusher-js) and then hung idle. Its
    one Redis cache failure did not recur.
- **Conformance.**
  - `make-cases.py` regenerates `cases.json` byte for byte.
  - A fresh `composer install` from the lock file, then `run-laravel.sh` (PHP 8.4.28, tzdata 2026.6), writes 11,628
    cases, **byte-identical** to the committed `recorded/laravel.json`.
  - `ValidationConformanceM15Tests` passes within the full suite, with 4 documented differences.
  - The new difference, `review/not-regex-backtrack-limit`, is sound: on the linear engine, `not_regex` gets the true
    "no match", where PCRE gives up and fails.
- **AOT proofs.** Validation, Views, Inertia, Cache, Cache.Redis and Broadcasting all publish (nix clang, lld and zlib)
  with 0 warnings, and each prints its OK line.
