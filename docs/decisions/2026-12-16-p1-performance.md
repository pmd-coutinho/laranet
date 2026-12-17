# P1 · Performance fixes from the M12–M18 benchmark batch

**Date:** 2026-12-16

**Status:** Implemented, reviewed, and rerun on macOS (2026-12-17). Allocations verified on Linux; paired wall-clock, P99, allocation and 10-minute soak reruns completed on macOS (`c364ca8` → `c1ccb00`, [`docs/evidence/p1-bench/macos/README.md`](../evidence/p1-bench/macos/README.md)). M14 is now **Kept**; M12, M15 and M17 remain **revise** with updated figures.

## Context

The deferred M12–M18 benchmark batch on macOS (Apple M1 Pro, 2026-12-16) found five allocation and hot-path misses:
1. **M17 authentication:** `+3.5–4.1 KB` per web request on the session guard against M9's hand-written login, `+1,976 B` on the token guard and `+2,208 B` on Sanctum against a hand-written bearer check.
2. **M15 validation:** `+6.25 KB` per validated HTTP request, and `7,568 B` and `2.6 µs` per passing `CreateIssueRequest` (`21,408 B` failing).
3. **M14 localization:** plural lookups `3.7–4.1×` `IStringLocalizer` (`~1,222–1,262 B`), placeholder lookups `1.42×`, and `+10.3–22.4 KB` on 100-post lists from per-row `@lang` with placeholders.
4. **M12 broadcasting:** `~189 B` allocated per delivery, process-wide over the 10-minute soak (it includes the HTTP trigger path). Server GC ran one gen0 collection in 10 minutes across 10 heaps, so RSS grew to `112.2 KB/conn` while the live heap stayed flat (`~20 KB/conn`).
5. **M18 mail rendering:** `306.1 µs` and `694.1 KB` per Markdown mail render: the CSS theme was parsed, its selectors compiled, and each element allocated during inlining, on every render.

M13's single-flight `remember` miss recheck (stampede protection) and Argon2id SIMD were left unchanged, as scoped.

## Review and rework

An independent review of the first version found one blocker and three majors, all behaviour changes the existing suite did not catch. They are fixed, each with a regression test in `tests/LaraNet.Tests/Performance/P1ReviewRegressionTests.cs` that fails on the first version and passes on the base:
- **B1:** `Request` had become its own `IServiceProvider`, and `request.Services` returned the pooled `Request`. Keyed services threw (500), and a provider captured in one request resolved the next request's scoped services instead of throwing `ObjectDisposedException`. `request.Services` is the request's scope provider again. The first version used the trick to skip resolving `GuardCurrentPasswordVerifier` in `request.Auth()`; that resolution is back, as in the base, so a verifier injected anywhere in the request is wired (the review's m4). It costs 208 B on every request that calls `Auth()`, the first scoped service the scope resolves. No safe alternative was found: anything that lets the verifier find the request from the scope needs a scoped resolution or a process-wide map.
- **M1:** `Authenticate` skipped `request.SetUser` for a guard that was already the default, so an application's own `Extend` guard as the default left the request user null. Reverted to the base.
- **M2:** the generator marked "static" `Rules()` methods and their output was cached per form type, so rules built from a static or `AsyncLocal` (the current tenant, the clock, configuration) were frozen at their first value. `Rules()` now runs on every call, as Laravel's `rules()` does. A compiled plan is reused only when the rules returned are exactly the rules it was compiled from: the same attributes in order, the same rule strings, and each rule object's strings recomputed for this run (`Rule.In` and `StringRule` are compared without building the string). A form keeps up to 4 plans; the generator no longer marks anything.
- **M3:** `SingletonProvider` factories ran with the first request's provider, so they could capture scoped services in an instance every request shares. They now get the root provider (`SingletonUserProviders`, a DI singleton built at `AddAuth`).

The minors and nits:
- **m1:** the M12 test measured `ServerChannel.Broadcast`, which only enqueues; reverting every broadcasting change left it at the same figure. The write-loop change it was meant to guard had no measurable effect on one harness (about 410 B and 396 B per 100-subscriber broadcast, process-wide, before and after) and introduced n2, so the write loop is back to the base. The test now measures what P1 still changes: per-connection state and large frames. The per-delivery claim is withdrawn.
- **m2, m3:** the allocation tests run in their own xUnit collection with parallelization disabled, take the minimum of 3 rounds after 200 warm-up iterations, and are Release-only (`ReleaseOnlyFact`; Debug compiles async state machines as classes). They also switch M19's testing hooks off while they measure: any test application turns them on for the whole process, and they bypass the session guard's guest fast path, which made the guest test fail in every full-suite run (376 B against 0 B alone).
- **m5:** every before/after figure below comes from one harness.
- **n1:** the placeholder bound (unchanged by P1) is gone, and every bound is the measured value plus a margin that the base exceeds.
- **n2:** gone with the write-loop revert.
- **n3:** the translator's choice cache holds only keys the catalog has in the requested locale, so the catalog bounds it. The colon cache, the plural-line cache (`MessageSelector`) and the stylesheet cache are keyed by text that can come from a caller (a missing key is its own line); the colon and plural-line caches skip long keys and start over when full, and the stylesheet cache, bounded at 64 sheets, starts over when full, so all three stay bounded and never stop caching for good.
- **n4:** the UTF-8 bytes of a token are cleared after hashing, in the rented pool buffer (`clearArray: true`) and on the stack.
- **n5:** the tests use per-application keys (`AddAppKey`), never the process-wide `APP_KEY`.
- **n6:** the P1 section of the roadmap no longer splits R1's results, and the GC guidance below says what was measured.

### Review history

1. **Independent review** of the first version: one blocker (B1), three majors (M1–M3), five minors (m1–m5) and six nits (n1–n6), described above.
2. **Fix round:** every finding fixed, with a regression test first for the blocker and each major. 13 revert checks: each fix, reverted alone, fails its own test. Proof on the rebased tree: Release build with 0 warnings, the full suite 3,923 of 3,923, all AOT proofs, the M14, M15 and M18 conformance recordings unchanged, and the M12 browser suite 5 of 5 in CSR and SSR.
3. **Recheck:** confirmed the fixes and the allocation figures, and found one new major and one nit.
   - **R1:** lazy rules (`Rule.RequiredIf(Func<bool>)` and the other five `Func<bool>` forms) were evaluated when the plan was matched, before `PrepareForValidation`, so a closure reading state that `PrepareForValidation` sets saw the old value. Lazy rules are no longer planned: a form that returns one takes the dynamic path, as on base. Regression test `R1_lazy_rules_see_the_state_PrepareForValidation_sets` (`RequiredIf` and `ExcludeIf`) fails on the previous tree and passes now; M15 allocations unchanged (1,720 B passing, 3,560 B failing).
   - **R2:** this record said all three caches skip long keys; corrected in n3 above.
4. **Second recheck:** ready to commit, nothing new. Its probes covered the `Unless` forms, lazy rules mixed with static ones, and one form switching between static and lazy rules; all match the dynamic path. Full suite 3,924 of 3,924.

## Before and after allocations

Linux, Release. Bytes per operation on the measuring thread (`GC.GetAllocatedBytesForCurrentThread`), the minimum of 3 rounds after 200 warm-up iterations, on the review's harness (the same code on every tree). "Base" is `7417487`. "First version" is the reviewer's figure for the version before the rework. "Final" is this change.

| Area | Scenario | Base | First version | Final | Final vs base |
|---|---|---:|---:|---:|---:|
| M17 | App with no auth (control) | 480 | 504 | 504 | +24 ¹ |
| M17 | Hand-written bearer (control) | 552 | 576 | 576 | +24 ¹ |
| M17 | `TokenGuard` | 2,512 | 1,056 | 1,264 | −50% |
| M17 | `SanctumGuard` | 2,752 | 1,064 | 1,272 | −54% |
| M17 | Session guest, M17 − M9 | +1,096 | 0 | 0 | −100% |
| M17 | Session signed in, M17 − M9 (`InMemoryUserProvider`, copies users) | +4,256 | +3,064 | +3,272 | −23% |
| M17 | Session signed in, M17 − M9 (the P1 test's stateless provider) | +2,347 | +1,155 | +1,360 | −42% |
| M15 | Passing `CreateIssueRequest` | 7,616 | 1,104 | 1,720 ² | −77% |
| M15 | Failing, custom messages | 19,312 | 2,944 | 3,560 ² | −82% |
| M15 | Failing, default messages | 20,936 | 15,840 | 16,456 ² | −21% |
| M14 | Plural `en` | 1,072 | 40 | 40 | −96% |
| M14 | Plural `pt` | 1,120 | 48 | 48 | −96% |
| M14 | Placeholders `en` | 64 | 64 | 64 | unchanged |
| M14 | 100-row `@lang` with 2 placeholders | 9,552 | 32 | 32 | −99.7%, output byte-identical |
| M12 | `Broadcast` to 100 subscribers, measuring thread | 1,216 | 1,216 | 1,216 | unchanged |
| M12 | Same, process-wide over 200 broadcasts (noisy) | ~411 | ~396 | ~396 | no measurable change |
| M12 | New connection | 1,615 | — | 1,511 | −104 B |
| M12 | Subscribe it to one channel and confirm | 392 | — | 256 | −136 B |
| M12 | 4 KB text frame (frame is 4,050 B) | 8,152 | — | 4,080 | one array instead of two |
| M18 | `OrderShipped.Render` | 838,636 (819 KB) | 453,899 | 453,835 (443 KB) | −46%, output byte-identical |

¹ The `Request` object is 24 B larger (a third inline item slot and the `AuthManager` field). The harness creates a `Request` per call; the HTTP host pools them, so a served request does not pay it.

² `Rules()` itself allocates 616 B for this form (the `RuleSet`, its lists and `Rule.In`), and runs on every call now (M2). The rest of the first version's saving is kept: matching the plan allocates nothing.

What the rework gave back against the first version: 208 B per `Auth()` request (B1, m4) and the cost of `Rules()` on each validation (M2). The macOS figures in Context are a different harness (BenchmarkDotNet and LoadRunner pages); they are not before/after pairs for the table.

## Regression tests

`tests/LaraNet.Tests/Performance/P1AllocationRegressionTests.cs` bounds each area (Release only, in the non-parallel `P1Allocation` collection). The bounds sit between the final figure and the base, so reverting a fix fails its test:

| Test | Final (test harness) | Bound | Base (test harness) |
|---|---:|---:|---:|
| Session guest delta / signed-in delta | 0 / 1,360 B | 256 / 1,536 B | 1,096 / 2,347 B |
| `TokenGuard` / `SanctumGuard` | 1,712 / 1,720 B | 2,000 B | 2,960 / 3,200 B |
| Validation passing / failing | 1,720 / 3,560 B | 2,000 / 4,000 B | 7,616 / 19,312 B |
| Plural `en` / `pt`, 100-row `@lang` | 40 / 48 B, 32 B | 160 B, 256 B | 1,072 / 1,120 B, 9,552 B |
| Connection, subscription, 4 KB frame overhead | 1,511 B, 256 B, 6 B | 1,560 B, 272 B, 8 B | 1,615 B, 392 B, 4,078 B (each file reverted alone: 1,567 B; 280 B; 4,078 B) |
| Mail render | 443 KB | 500 KB | 819 KB |

`P1ReviewRegressionTests` covers B1 (keyed services, `request.Services` is the scope, a captured provider throws after its request), m4 (a constructor-injected current-password verifier), M1 (a custom default guard), M2 (an `AsyncLocal` tenant list and a static limit), M3 (the singleton factory's provider) and n4.

## What changed and why it is safe

### 1. M17 authentication (`src/LaraNet.Core/Auth/`, `Request.cs`, `WebMiddleware.cs`)
- **Guard keys cached on `GuardDefinition`:** `SessionKey`, `RecallerName`, `RecallerCookiePrefix` and `PasswordHashKey` are built once per guard definition. The definition is immutable.
- **Provider registration:** `AuthOptions.Provider(name, instance)` registers one shared, stateless provider; `SingletonProvider(name, factory)` builds one from the root provider the first time a request needs it. Factories registered with `Provider(name, factory)` still run once per request.
- **Single-slot storage:** `AuthManager` keeps its first guard and provider inline, with an overflow dictionary for more. The request keeps its `AuthManager` in a field and has three inline item slots, so an authenticated request does not grow an item dictionary. `GuardActingAsDriver` reads the field.
- **Guest fast path:** with a default session guard, `AuthenticateSession` returns at once when the request has neither the guard's session key nor its remember cookie, and testing hooks are off. `ActingAs`, guard switching, remember-me and logout take the full path.
- **Fewer allocations per check:** event dispatch overloads without closures, token hashing on the stack (pooled and cleared above 84 characters), a one-entry credential dictionary for the token guard, and a dedicated `SanctumRequestGuard`.

### 2. M15 validation (`src/LaraNet.Core/Validation/`, `ValidationGenerator.cs`)
- **Compiled rule plans, keyed by the exact rules:** see M2 above. Rule sets with wildcards, conditional, `forEach`, object, database or extension rules, lazy rules such as `Rule.RequiredIf(Func<bool>)` (whose string must be computed after `PrepareForValidation`, as on base), and Precognition-filtered runs, take the dynamic path. When `WithValidator` changes the rules, the validator builds its rule table from the plan first.
- **Lazy state:** the message bag, the failed-rule and auxiliary collections, custom values and the regex budget (unless one is observed) are created when first needed. Custom messages and attributes are read in place until changed.
- **No input clone** unless a key contains `.` or `*`, or an `exclude` rule removes one.
- **Lazy `request.Validated()`:** the validator is stored and the validated data computed on first use.
- **Integer fast path** for `between`, `max`, `min` and `size`, and no placeholder pass for a custom message without `:`.
- The generated converter sizes its `ValidationArray` to the member count.

### 3. M14 localization (`src/LaraNet.Core/Localization/`, `src/LaraNet.Core/Views/`, `src/LaraNet.Generators/Views/`)
- **Cached plural parsing and colon positions** (bounds in n3 above). Up to 8 replacements use an inline stack buffer, and `long` counts are formatted on the stack.
- **`@lang` and `@choice` stream into `HtmlWriter`:** the Blade emitter writes `__write_lang` and `__write_choice`, which write the literal parts and the escaped values straight to the writer. `BladeSemanticCheck` knows them for LN111–LN113. The M14 conformance corpus is unchanged.

### 4. M12 broadcasting (`src/LaraNet.Core/Broadcasting/Server/`)
- **Per-connection state:** the channel set keeps one channel inline before it allocates a `HashSet`; the control-frame buffer is a `stackalloc` of at most 125 bytes; the idle `PipeReader` buffer is 1 KB instead of 4 KB; a subscription allocates its held-frame list only while unconfirmed frames wait.
- **Text frames** are encoded straight into the frame array (before, a payload over 1 KB was encoded into its own array first).
- The write loop is the base's (see m1).

#### GC guidance for a standalone broadcasting host

What was measured, in the macOS soak (`docs/evidence/m12-bench/macos/README.md`, 900 sockets, 10 events per second):
- **Server GC** (the ASP.NET Core default), 10 minutes: 1 gen0 collection; RSS per connection rose from 55.8 KB to 112.2 KB and was still rising, with a flat live heap (about 20 KB per connection). P50 5.74 ms, P99 15.60 ms.
- **Workstation GC** (`<ServerGarbageCollection>false</ServerGarbageCollection>`): 12 gen0 collections; RSS flat at 55.8 KB per connection; P50 5.7 ms, P99 15.3 ms. That initial run was cut at **7 of 10 minutes**; the 2026-12-17 P1 rerun completed the full **10-minute** Workstation GC soak, staying flat at **47.2 → 49.1 KB/conn** (P50 5.73 ms, P99 16.38 ms, 540,630 / 540,630 delivered).

What was not measured: Server GC with `DOTNET_GCConserveMemory`, a capped `DOTNET_GCHeapCount`, or `DOTNET_GCgen0size`. DATAS (dynamic adaptation, the .NET 9+ default for Server GC) was very likely already on in the measured Server GC run.

**Guidance:** for a standalone broadcasting host, Workstation GC is the measured option. The others are candidates to measure, not recommendations. The JSON API and web hosts keep Server GC.

### 5. M18 mail rendering (`src/LaraNet.Mail/Rendering/CssInliner.cs`, `CssSelector.cs`)
- **Compiled stylesheets cached by CSS text:** the theme and each `<style>` block are parsed, sorted by specificity, and have their selectors and property strings compiled once (bounds in n3 above). One theme's rules cannot reach another's: the key is the CSS itself.
- **Properties merged in place,** no property split for an element without a `style` attribute, and span scans instead of `string.Split` and LINQ in selector matching. The tie-break order is the base's, and the M18 conformance corpus is unchanged.

## 2026-12-17 · macOS rerun results

Run on Apple M1 Pro (8P + 2E cores, 16 GB RAM), macOS 27.2.1 (`arm64`), .NET SDK 10.0.405 (runtime 10.0.16), Apple Command Line Tools `26.6.0.0.1781586589`, Release builds, on AC power under `caffeinate -dimsu`, unpinned (macOS has no `taskset`), with native Homebrew PostgreSQL 17.12 and Redis 8.12.2. Workstation GC for BenchmarkDotNet, Server GC for `Publishing.App` HTTP hosts, and both Workstation GC and Server GC for the 10-minute `BroadcastSoak` runs. **Only paired ratios are comparable with Linux results.** Paired before (`c364ca8`) → after (`c1ccb00`) evidence in [`docs/evidence/p1-bench/macos/README.md`](../evidence/p1-bench/macos/README.md).

- **M14 · Localization (now Kept):**
  - BenchmarkDotNet: plural `en` **371.4 → 82.8 ns** (0.22×; **0.83× `IStringLocalizer`**), 936 → 64 B; plural `pt` **391.3 → 79.9 ns** (0.20×; **0.81× `IStringLocalizer`**), 928 → 56 B; placeholders `en` 168.2 → 157.7 ns (1.36× `.resx`), `pt` 170.2 → 162.8 ns (1.40× `.resx`).
  - LoadRunner `pages` (3 interleaved pairs): 100-post list **−10,840 B/req** (81,116 → 70,276 B, throughput 102.2%, P99 0.978×); encoding-heavy 100-post list **−23,062 B/req** (106,992 → 83,972 B, throughput 102.4%, P99 0.990×). Eliminates M14's 100-post allocation and P99 misses.
- **M15 · Validation (remains revise):**
  - BenchmarkDotNet (`CreateIssueRequest`): passing **2,479.7 → 560.8 ns** (0.23×; 4.25× FluentValidation, **0.68× DataAnnotations**) and **7,568 → 1,720 B** (−77%, below DataAnnotations' 1,840 B); failing **12,284 → 7,117 ns** (0.58×) and **21,408 → 12,296 B** (−43%).
  - LoadRunner `policy` (3 interleaved pairs): **−3,021 to −3,074 B/req** across 200/403/404 (throughput 99.2–100.2%, P99 0.960–1.025×), halving M15's HTTP allocation delta against pre-M15 hand-written `Validate()` from +6.25 KB to ~+3.2 KB/req (still above the 512 B / 10% comparison-rule threshold).
- **M17 · Authentication (remains revise):**
  - BenchmarkDotNet (`GuardBenchmarks`): `TokenGuard` **857.9 → 600.6 ns** (0.70×; **0.94× hand-written bearer**) and **2,456 → 1,264 B** (+760 B over hand-written's 504 B, down from +1,976 B); `SanctumGuard` **1,138.6 → 929.1 ns** (0.82×; 1.45× bearer) and **2,688 → 1,272 B** (+768 B, down from +2,208 B).
  - LoadRunner `pages` (3 interleaved pairs): signed-in pages **−974 to −978 B/req** (e.g. home page 24,011 → 23,037 B, edit form 38,128 → 37,152 B), leaving ~+3 KB/req over M9's hand-written login; Argon2id unchanged at 1.62× PHP.
- **M18 · Mail rendering (Kept):**
  - BenchmarkDotNet: `RenderHtml` **304.0 → 147.9 µs** (0.49×, 2.06× faster) and **694.4 → 378.0 KB** (−46%); `SendToArrayMailer` **436.7 → 279.2 µs** (0.64×) and **1,241.7 → 925.2 KB** (−25%).
- **M12 · Broadcasting soak (remains revise):**
  - Full 10-minute Workstation GC soak (900 sockets, 10 channels, 10 events/s): settled **33.4 KB/conn** (1.48× Reverb), broadcast **47.2 → 49.1 KB/conn** (flat over all 10 minutes, **2.18× Reverb**, down from 2.44× before P1), P50 **5.73 ms** (0.44× Reverb), P99 **16.38 ms** (0.61× Reverb), 540,630 / 540,630 delivered, 0 errors.
  - 10-minute Server GC soak: settled **31.4 KB/conn** (1.40× Reverb), broadcast **51.3 → 108.9 KB/conn** (4.76× Reverb, plateaued at 102.6 KB/conn min 6–9), P50 **5.84 ms** (0.45× Reverb), P99 **13.41 ms** (0.50× Reverb), 540,450 / 540,450 delivered, 0 errors. Memory under broadcast remains over the 1.5× Reverb keep criterion.
