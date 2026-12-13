# M2 · Validate draft requests before persistence

**2026-12-13 · Release revision `badd2a4`.** **Pass.** All six validation scenarios and three unchanged control workloads met the median targets. Keep the typed form request.

## What we tested

Can a controller accept a typed draft, leave decoding and field errors to LaraNet, and still match Minimal API on both success and rejection? The [M2 gate](../../ROADMAP.md#m2--validate-and-render-errors-consistently) requires rejected requests to stop before writing, concurrent duplicate slugs to remain safe and the controller to avoid parsing and formatting field errors.

The [comparison rules](../../ROADMAP.md#comparison-rules) use the median of three paired runs at each load. Target at least 90% of reference throughput and at most 1.10× reference P99. Investigate database overhead above 512 B/request or 10%, user control overhead above 128 B/request and health overhead at or above 1,024 B/request. Unexpected errors invalidate a measurement.

Both hosts share [field rules](../../src/PoC.Data/Contracts.cs), error messages, source-generated JSON settings, EF Core store, schema and unique index. [Minimal API](../../benchmarks/MinimalApi.Baseline/Program.cs) now reads the JSON stream explicitly so it can return the same error body and defer store resolution. The paired results compare the same M2 contract. Comparing M2 with M1 cannot isolate the cost of validation because the reference binding changed too.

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
- **Controls.** Health and user read allocations matched [Phase 2](../../BENCHMARK_REPORT.md#62-phase-2-sustained-load-benchmark-phase-1-vs-phase-2-vs-minimal-api). User creation rose from 1,112 to 1,160 B, still 640 B below Minimal API. LaraNet recorded one Gen1 collection during each health run and one Gen2 collection on user creation in runs 1 and 3. No validation run had a Gen1 or Gen2 collection. These short runs cannot establish retained heap behavior.

### Where the extra 48 B went

An isolated .NET 10 Release probe used a `DefaultHttpContext` with `Request.ContentType = "application/json"`. After 20,000 warmup calls, `GC.GetAllocatedBytesForCurrentThread()` increased by 4,800,000 bytes over 100,000 calls to `Request.HasJsonContentType()`. The resulting 48 B/call matches the control increase. An ordinal case-insensitive comparison followed by the built-in fallback allocated zero on this exact header. The probe measured 224 B/call for the built-in check on `application/json; charset=utf-8`. The timed requests used the bare media type. Keep the standard parser for now. If future traffic makes this worth tuning, compare the exact-match shortcut and fallback with both header forms and vendor JSON types.

## Developer experience

The [draft request](../../src/PoC.App/App/Http/Requests/CreateDraftRequest.cs) implements `IFormRequest` with the shared validator. The [controller](../../src/PoC.App/App/Http/Controllers/PostController.cs) receives validated data and only maps the store result to 201 or 409. It has no body reader, field dictionary or JSON exception handler. Valid input creates no error dictionary.

Changing a shared DTO still requires updating the local [JSON context](../../src/PoC.App/App/Models/User.cs). Binding follows parameter order. Placing the body before `IPostStore` avoids constructing the store on rejection. The HTTP test guards that ordering. If a second form repeats this constraint, consider binding form requests first in the generator.

## Reproduce

Apple M1 Pro, macOS 27.2.1 arm64, .NET SDK 10.0.405, runtime 10.0.16, Server GC on both hosts, PostgreSQL 17.12 on loopback and Npgsql EF Core provider 10.0.4. The runner uses a separate migrated schema per host and resets the table after write warmup. Each pair runs the hosts sequentially. Run 2 starts Minimal API first. Each scenario gets 3 seconds of warmup and 8 seconds of measurement. The runner samples every validation latency and every fourth in-memory latency.

From `LaraNet.PoC` with the [local test database](../../README.md#build--test) available, run the following in Bash.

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

## Decision and next experiment

Continue with the typed validator. Revisit this decision if invalid bodies start resolving the store, a repeated load test misses the latency target, or malformed input is common enough to justify an allocation profile. Include rejection traffic in the long-running M7 test.

For [M3](../../ROADMAP.md#m3--decide-how-much-of-eloquent-to-build), implement a published-post lookup by slug with direct EF Core, then try a typed query extension. Compare generated SQL, query count, 404 handling and handwritten code. Keep EF Core as the default until the convenience layer earns its place across multiple tasks.
