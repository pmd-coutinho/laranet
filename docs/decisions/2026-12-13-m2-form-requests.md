# M2 · Validate draft requests before persistence

**2026-12-13 · Release revision `4dc5f9e`.** **Pass.** All six validation scenarios and three unchanged control workloads met the median targets. Keep the typed form request. See the [JSON allocation follow-up](#json-allocation-follow-up) for the latest measurements.

## What we tested

Can a controller accept a typed draft, leave decoding and field errors to LaraNet, and still match Minimal API on both success and rejection? The [M2 gate](../history/milestones-m0-m10.md#m2--validate-and-render-errors-consistently) requires rejected requests to stop before writing, concurrent duplicate slugs to remain safe and the controller to avoid parsing and formatting field errors.

The [comparison rules](../../ROADMAP.md#comparison-rules) use the median of three paired runs at each load. Target at least 90% of reference throughput and at most 1.10× reference P99. Investigate database overhead above 512 B/request or 10%, user control overhead above 128 B/request and health overhead at or above 1,024 B/request. Unexpected errors invalidate a measurement.

Both hosts share [field rules](../../samples/Publishing/Publishing.Data/Contracts.cs), error messages, source-generated JSON settings, EF Core store, schema and unique index. [Minimal API](../../benchmarks/MinimalApi.Baseline/Program.cs) now reads the JSON stream explicitly so it can return the same error body and defer store resolution. The paired results compare the same M2 contract. Comparing M2 with M1 cannot isolate the cost of validation because the reference binding changed too.

## Correctness

- All 32 Release tests passed on three consecutive runs. The [HTTP tests](../../tests/LaraNet.Tests/DraftFormTests.cs) use the sample routes and generated dispatcher. They count store resolutions and exercise malformed input, missing fields, slug syntax, Unicode lengths, embedded NUL, valid creation and conflicts.
- A downstream `JsonException` produces a generic JSON 500. The HTTP response and server log share the same correlation ID. A standalone kernel test also covers generating an ID. The decoder catches JSON errors only while reading the body.
- Both hosts passed [preflight](../../benchmarks/LaraNet.LoadRunner/Program.cs) with one connection. Empty input, JSON null and malformed JSON returned 400. A valid payload sent as plain text returned 415. Invalid fields returned 422. All executed zero SQL commands. Two concurrent creates of the same slug yielded one 201, one 409 and one row. The runner also checked fresh reads and recovery after cancellation.
- Review identified two cases introduced or exposed by manual decoding. Both hosts now check the JSON media type and preserve Kestrel client errors during reads. A live request declaring a 35,000,000-byte body with `Expect: 100-continue` returned the same generic 413 on both hosts. A separate in-memory check compared status and JSON for 27 bodies, including type mismatches and invalid Unicode escapes.

## Paired HTTP results

Each cell gives the median and range across runs. Single values were unchanged at the reported precision. Throughput and P99 are LaraNet divided by Minimal API. Extra bytes are paired differences from the server allocation counters. Absolute allocation columns are separate medians, so their difference can vary from the paired delta.

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, LaraNet / Minimal API |
|---:|---|---:|---:|---:|---:|
| 16 | 201 draft | 100.7% (97.1–101.9%) | 0.971× (0.969–1.063×) | +310 (+290 to +311) | 16,444 / 16,141 |
| 16 | 422 fields | 98.1% (97.9–105.6%) | 1.035× (0.832–1.085×) | -8 | 1,000 / 1,008 |
| 16 | 400 malformed | 100.7% (100.7–121.1%) | 0.976× (0.671–1.072×) | -104 | 4,416 / 4,520 |
| 32 | 201 draft | 97.3% (96.6–100.2%) | 0.999× (0.980–1.004×) | +311 (+270 to +346) | 16,496 / 16,188 |
| 32 | 422 fields | 98.1% (96.4–100.6%) | 1.070× (0.923–1.085×) | -8 | 1,000 / 1,008 |
| 32 | 400 malformed | 104.1% (100.0–126.0%) | 0.935× (0.906–0.993×) | -104 | 4,416 / 4,520 |
| 64 | Health | 99.5% (99.1–103.6%) | 0.987× (0.962–1.000×) | -656 | 360 / 1,016 |
| 64 | User read | 100.6% (100.5–101.5%) | 0.989× (0.971–1.030×) | -24 | 688 / 712 |
| 64 | User create | 101.1% (99.0–108.2%) | 1.003× (0.917–1.023×) | -640 | 1,160 / 1,800 |

- **Writes.** A draft cost an extra 310–311 B/request at the two loads (+1.9% median in each). The largest individual delta was +346 B. Every successful draft executed one command. Both rejection paths executed zero. There were no pool waits, timeouts, unexpected statuses or transport errors in the retained runs.
- **Rejected input.** At 32 workers, 422 responses came closest to the P99 target at 1.070×. Malformed JSON allocated 4.4× as much as invalid fields on LaraNet and 4.5× as much on Minimal API. Both decoders use the exception path for malformed JSON. These are whole-request figures and cannot isolate the cost of the exception itself. The 121% and 126% throughput ratios on individual 400 runs did not repeat consistently. Treat the results as comparable.
- **Controls.** Health and user read allocations matched [Phase 2](../benchmarks/report.md#62-phase-2-sustained-load-benchmark-phase-1-vs-phase-2-vs-minimal-api). User creation rose from 1,112 to 1,160 B, still 640 B below Minimal API. LaraNet recorded one Gen1 collection during each health run and one Gen2 collection on user creation in runs 1 and 3. No validation run had a Gen1 or Gen2 collection. These short runs cannot establish retained heap behavior.

### Where the extra 48 B went

An isolated .NET 10 Release probe used a `DefaultHttpContext` with `Request.ContentType = "application/json"`. After 20,000 warmup calls, `GC.GetAllocatedBytesForCurrentThread()` increased by 4,800,000 bytes over 100,000 calls to `Request.HasJsonContentType()`. The resulting 48 B/call matches the control increase. An ordinal case-insensitive comparison followed by the built-in fallback allocated zero on this exact header. The probe measured 224 B/call for the built-in check on `application/json; charset=utf-8`. The timed requests used the bare media type. This motivated the follow-up below.

## Developer experience

The [draft request](../../samples/Publishing/Publishing.App/App/Http/Requests/CreateDraftRequest.cs) implements `IFormRequest` with the shared validator. The [controller](../../samples/Publishing/Publishing.App/App/Http/Controllers/PostController.cs) receives validated data and only maps the store result to 201 or 409. It has no body reader, field dictionary or JSON exception handler. Valid input creates no error dictionary.

Changing a shared DTO still requires updating the local [JSON context](../../samples/Publishing/Publishing.App/App/Models/User.cs). Binding follows parameter order. Placing the body before `IPostStore` avoids constructing the store on rejection. The HTTP test guards that ordering. If a second form repeats this constraint, consider binding form requests first in the generator.

## Reproduce

Apple M1 Pro, macOS 27.2.1 arm64, .NET SDK 10.0.405, runtime 10.0.16, Server GC on both hosts, PostgreSQL 17.12 on loopback and Npgsql EF Core provider 10.0.4. The runner uses a separate migrated schema per host and resets the table after write warmup. Each pair runs the hosts sequentially. Run 2 starts Minimal API first. Each scenario gets 3 seconds of warmup and 8 seconds of measurement. The runner samples every validation latency and every fourth in-memory latency.

From `LaraNet.PoC` with the [local test database](../../CONTRIBUTING.md#test-services) available, run the following in Bash.

```bash
set -e
dotnet build -c Release
for attempt in 1 2 3; do dotnet test -c Release --no-build; done
runner=(dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll
        src/PoC.App/bin/Release/net10.0/PoC.App.dll
        benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll)
db=(--connection-string 'Host=127.0.0.1;Port=5432;Database=laranet_test')
"${runner[@]}" --suite all --validate-only --db-max-pool-size 1 --reverse-order "${db[@]}"
for workers in 16 32 64; do
  args=(--suite validation --db-max-pool-size 32 "${db[@]}")
  if [[ $workers == 64 ]]; then args=(--suite inmemory); fi
  for run in 1 2 3; do
    order=()
    if [[ $run == 2 ]]; then order=(--reverse-order); fi
    "${runner[@]}" "$workers" 3 8 "${args[@]}" "${order[@]}"
  done
done
```

- 16 workers, pool 32 · [run 1](../evidence/m2/validation-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m2/validation-c16-pool32-run2-rev.txt) · [run 3](../evidence/m2/validation-c16-pool32-run3.txt)
- 32 workers, pool 32 · [run 1](../evidence/m2/validation-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m2/validation-c32-pool32-run2-rev.txt) · [run 3](../evidence/m2/validation-c32-pool32-run3.txt)
- 64 workers, in memory · [run 1](../evidence/m2/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m2/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m2/inmemory-c64-run3.txt)

The [interrupted 16-worker pair](../evidence/m2/validation-c16-pool32-run3-interrupted.txt) spanned 10:03:33–10:25:25 local time. The macOS power log recorded sleep at 10:03:38 and wake at 10:24:34. Its 422 P99 ratio was 3.067×. We excluded the whole pair from the table and repeated it after the controls with the same settings and host order. All uninterrupted validation pairs took about 71 seconds.

## JSON allocation follow-up

**2026-12-13 · Release revision `f65220b`.** **Keep both changes.** All eleven workload medians met the roadmap thresholds. User creation returned to 1,112 B/request in all three control runs, recovering the full 48 B. Health and user reads stayed at 360 and 688 B.

### Changes and checks

- The [content-type check](../../src/LaraNet.Core/Http/FormRequest.cs) recognizes `application/json` and `application/json; charset=utf-8` with case-insensitive equality. All other spellings still go through `HasJsonContentType()`, including vendor media types. The timed client used the bare header.
- The [dispatcher](../../src/LaraNet.Generators/RouteDispatcherGenerator.cs) opts form classes with JSON metadata into a bounded syntax check. For a known body size of 1–4,096 bytes, it uses an already available, complete, single-segment buffer. A non-final `Utf8JsonReader` can report incomplete input without throwing. Complete values still go through normal deserialization, including validation of trailing input. This adds a second scan on eligible valid bodies. The threshold limits that cost. It is an implementation choice, and the HTTP measurements cover small drafts.
- The streaming path remains available for larger or fragmented requests, unknown lengths, custom root converters and ordinary DTOs. The [tests](../../tests/LaraNet.Tests/DraftFormTests.cs) cover cancellation, backpressure, middleware inspecting a prefix, a UTF-8 BOM, JSON options and a converter that accepts a number. The reviewer raised a possible cursor rewind after a prefix read. We could not reproduce a failure on .NET 10. The fallback now retains the bytes and marks the inspected prefix as examined.
- All 45 Release tests passed. Both hosts passed the expanded HTTP preflight with a one-connection pool. An additional local check compared 332 responses for agreement on status and JSON across single writes, split and chunked sends, media types, malformed bytes and truncated bodies. A separate oversized request returned 413 on each host.

### Results after the changes

Use the [same commands and environment](#reproduce) at `f65220b`. The [runner](../../benchmarks/LaraNet.LoadRunner/Program.cs) keeps the original truncated object and adds a missing value inside a closed object. The latter has no earlier M2 measurement. The Minimal API request handlers are unchanged. Both hosts now report total GC pause ticks on the diagnostics route.

Ratios compare LaraNet to Minimal API within a pair. Extra bytes are paired differences. Values show medians and ranges. Absolute bytes per request are separate medians.

| Workers | Scenario | Throughput | P99 | Extra B/request | B/request, LaraNet / Minimal API |
|---:|---|---:|---:|---:|---:|
| 16 | 201 draft | 95.1% (93.7–98.4%) | 1.091× (1.014–1.313×) | +283 (+268 to +294) | 16,397 / 16,121 |
| 16 | 422 fields | 100.3% (92.1–100.7%) | 0.969× (0.800–1.975×) | -56 | 952 / 1,008 |
| 16 | 400 truncated | 138.3% (137.9–142.2%) | 0.448× (0.411–0.578×) | -4248 | 272 / 4,520 |
| 16 | 400 syntax | 124.6% (122.5–129.5%) | 0.619× (0.578–0.627×) | -2624 | 1,216 / 3,840 |
| 32 | 201 draft | 99.9% (96.4–108.9%) | 1.002× (0.993–1.017×) | +265 (+214 to +293) | 16,452 / 16,204 |
| 32 | 422 fields | 99.6% (99.5–100.4%) | 0.995× (0.944–1.076×) | -56 | 952 / 1,008 |
| 32 | 400 truncated | 141.8% (141.4–146.5%) | 0.940× (0.908–0.990×) | -4248 | 272 / 4,520 |
| 32 | 400 syntax | 132.2% (127.3–133.2%) | 0.985× (0.960–0.997×) | -2624 | 1,216 / 3,840 |
| 64 | Health | 102.9% (102.6–103.6%) | 0.966× (0.929–0.969×) | -656 | 360 / 1,016 |
| 64 | User read | 99.4% (99.2–103.9%) | 1.003× (0.995–1.019×) | -24 | 688 / 712 |
| 64 | User create | 102.7% (100.2–103.6%) | 1.008× (0.983–1.026×) | -688 | 1,112 / 1,800 |

- **Truncation.** Allocations fell from 4,416 B in the original LaraNet runs to 272 B/request (−93.8%). A first-chance exception probe confirmed the original truncated object returns 400 without throwing a JSON exception. The paired throughput improvement was consistent across host order and both loads.
- **Invalid syntax.** An object missing a value before a comma still throws a JSON exception during the syntax check. It used 1,216 B/request versus 3,840 B on the reference (−68.3%). These two samples do not predict the cost of every malformed input, particularly type errors during conversion or streamed bodies.
- **Valid requests.** At 16 workers draft throughput fell from 100.7% to 95.1% of the paired reference, and the P99 ratio rose from 0.971× to 1.091×. At 32 workers the new ratios were 99.9% and 1.002×. At 16 workers the reversed pair had a draft P99 of 2.61 vs 1.98 ms. Mean database command time also differed (0.491 vs 0.453 ms). In run 3, the 422 P99 was 0.76 vs 0.39 ms. Neither spike coincided with Gen2 or pool waits. The short runs cannot attribute a P99 change to parsing or GC.
- **Database behavior.** One SQL command per successful draft, zero for all three rejection workloads. There were no pool waits or timeouts. Neither host recorded unexpected errors.

The [isolated valid-reader probe](../evidence/m2-json/valid-reader-probe.md) measured the tradeoff. The syntax check plus span deserialization took 97 ns more than stream deserialization for a 103-byte draft and 652 ns more for 4,062 bytes. Allocations were identical for each size. The probe excludes HTTP, pipe handling and SQL. Keep the 4 KiB cap and remeasure with representative draft sizes before extending this to other endpoints.

### GC watch

Each Gen2 count is the sum of three measured windows. Each pause figure is the median total server pause time across **all** generations during an eight-second window. This uses the change in `GC.GetTotalPauseDuration()` between diagnostics snapshots and excludes warmup. The original run recorded collection counts only.

| Workers | Scenario | Gen2, LaraNet / Minimal API | GC pause ms, LaraNet / Minimal API |
|---:|---|---:|---:|
| 16 | 201 draft | 0 / 0 | 61.79 / 52.28 |
| 16 | 422 fields | 0 / 0 | 11.73 / 8.90 |
| 16 | 400 truncated | 0 / 0 | 2.59 / 51.65 |
| 16 | 400 syntax | 0 / 0 | 9.34 / 46.47 |
| 32 | 201 draft | 0 / 0 | 75.39 / 72.91 |
| 32 | 422 fields | 0 / 0 | 11.52 / 10.52 |
| 32 | 400 truncated | 0 / 0 | 4.84 / 62.83 |
| 32 | 400 syntax | 0 / 0 | 13.06 / 51.36 |
| 64 | Health | 0 / 0 | 4.52 / 11.90 |
| 64 | User read | 0 / 0 | 8.99 / 7.70 |
| 64 | User create | 2 / 0 | 13.84 / 26.02 |

LaraNet recorded one Gen2 collection on user creation in runs 1 and 2, the same count as the original three pairs. P99 was 2.30 and 2.26 ms in those runs and 2.29 ms without Gen2. Health recorded one Gen1 in each run. Counts include activity from the whole server process. Each workload follows earlier requests in the same process, so the endpoint being timed need not have caused a collection. Keep monitoring Gen2, total pauses and P99 together. Check retained heap after collections in a longer mixed-load run before drawing conclusions about memory growth.

### Raw follow-up runs

- 16 workers, pool 32 · [run 1](../evidence/m2-json/validation-c16-pool32-run1.txt) · [run 2 (reversed)](../evidence/m2-json/validation-c16-pool32-run2-rev.txt) · [run 3](../evidence/m2-json/validation-c16-pool32-run3.txt)
- 32 workers, pool 32 · [run 1](../evidence/m2-json/validation-c32-pool32-run1.txt) · [run 2 (reversed)](../evidence/m2-json/validation-c32-pool32-run2-rev.txt) · [run 3](../evidence/m2-json/validation-c32-pool32-run3.txt)
- 64 workers, in memory · [run 1](../evidence/m2-json/inmemory-c64-run1.txt) · [run 2 (reversed)](../evidence/m2-json/inmemory-c64-run2-rev.txt) · [run 3](../evidence/m2-json/inmemory-c64-run3.txt)

## Decision and next experiment

Continue with the typed validator. Revisit this decision if invalid bodies start resolving the store, a repeated load test misses the latency target, or longer tests reveal a sustained cost on valid requests. Include rejection traffic in the long-running M7 test.

For [M3](../history/milestones-m0-m10.md#m3--decide-how-much-of-eloquent-to-build), implement a published-post lookup by slug with direct EF Core, then try a typed query extension. Compare generated SQL, query count, 404 handling and handwritten code. Keep EF Core as the default until the convenience layer earns its place across multiple tasks.
