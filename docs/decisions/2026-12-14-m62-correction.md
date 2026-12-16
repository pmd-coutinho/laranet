# M6.2 · Correction pass

14 December 2026 · Base `8b50a24` with the changes in this review. This record supplements the [original decision](2026-12-14-m6.2-developer-experience.md). Historical measurements remain in their original directories.

## What changed

| Reproduction | Correction |
|---|---|
| An HTTP query could assign internal properties and public properties with internal setters | The generator restricts automatic property binding to public setters and public init accessors |
| A validator could clear a required value and pass a null into an action, or supply a default and produce a 422 with null errors | Validate once and check final, readable properties. A matching property determines its own requiredness even if its constructor parameter is nullable |
| A base `[JsonIgnore]` could suppress a visible override. A plain field could shadow a JSON-bound base property | Use attributes declared on the selected member. Skip plain fields and qualify a hidden base property when emitting the check |
| Scalar query binding in the Minimal API sample dropped empty repeated values. Integer parsing accepted trailing NUL | Check the value count and reject NUL. The [contract checker](../../samples/contract_check.py) now checks the exact bytes for seven more query errors, including the order of combined errors |
| Packing through a symlink flattened the template directories | Resolve the physical path and test creation and route listing with an isolated template hive |
| Empty array expansion failed on macOS Bash 3.2 | Share one [paired runner](../../scripts/bench/run-pairs.sh) with an optional reverse-order argument. The historical entry points retain their original pair counts |

## Acceptance and scope

Apply the [M6.1 keep rule](../history/milestones-m0-m10.md#m61--simplify-everyday-endpoint-development). Retain form checking and route inspection. Keep strict query binding **provisional**. It eliminated parsing in the issue tracker, but the publishing API deliberately accepts lenient values. Wait for another consumer with the same strict contract before expanding this feature. Forcing a migration now would change existing behavior.

The non-null checks are shallow and apply to the documented bindable members. A validator still sees unvalidated input. The [package guide](../guide/validation.md#query-strings) explains the distinction. The applications share validation rules, while the two HTTP stacks now check raw key multiplicity independently.

## Verification protocol

Use the M7 machine described in the [pilot record](2026-12-14-m7-pilot.md). Repack `0.4.0-local`, build both samples from packages, run each contract on a fresh process, then run alternating Release issue pairs and the three policy pairs. Use the [roadmap comparison rules](../../ROADMAP.md#comparison-rules). The policy retest specifically checks the earlier 404 allocation outlier. Compare against the same-machine reference, since the original run used a different OS and CPU.

```sh
scripts/check-template.sh
dotnet build LaraNet.PoC.sln -c Release -m:1
dotnet test LaraNet.PoC.sln -c Release -m:1 --no-build
dotnet build samples/IssueTracker.LaraNet -c Release --force
dotnet build samples/IssueTracker.MinimalApi -c Release
# Run samples/contract_check.py against each newly started sample, then stop both.
scripts/run-pairs.sh m62-correction 3 issues
scripts/run-pairs.sh m62-correction 3 policy
python3 benchmarks/summarize_pairs.py docs/evidence/m62-correction/*.txt
```

## Correctness and issue tracker results

The Release build completed without warnings and all 280 tests passed, including the M7 receiver test. The additional regressions first reproduced the property binding and null handling failures. Five of the seven extra HTTP cases failed against the original Minimal API sample. Both applications now pass all 68 cases on clean starts. Packing through a symlink, installing the template, building from its root and running `--routes` all passed on macOS with Bash 3.2.

[Six pairs](../evidence/m62-correction/) at 64 workers, three in each host order. Each scenario had three seconds of warmup and eight seconds of measurement. The values below are medians of the paired ratios with the range in parentheses. Zero unexpected errors.

| Issue operation | Throughput vs Minimal API | P99 ratio |
|---|---:|---:|
| List 200 | 104.2% (95.9–113.9%) | 0.974× (0.871–1.016) |
| Show 200 | 103.5% (101.8–119.6%) | 0.956× (0.928–1.006) |
| Invalid create 422 | 105.8% (104.8–109.0%) | 0.964× (0.952–0.979) |
| Non-owner edit 403 | 107.6% (104.6–113.0%) | 0.954× (0.925–0.990) |
| Owner edit 200 | 106.0% (104.0–108.9%) | 0.966× (0.909–0.993) |
| Create 201 | 104.2% (101.6–107.9%) | 0.992× (0.920–1.014) |

The final hidden-base regression was added after the timed issue pairs. Its fix changes discovery of hidden properties, which none of the issue tracker queries use. Both packaged contracts and the template were rerun with the final generator.

## PostgreSQL policies

At 16 workers with a pool limit of 32, the first three pairs had median throughput of 101.0–103.8%. Owner edit, non-owner denial and missing posts passed the P99 target. Anonymous 401 missed at 1.105×. That path ran zero SQL and allocated 538 B/request against 858 on Minimal API. Its P99 was lower in the reversed pair and higher in both forward pairs. GC pauses were 8.3–12.4 ms on LaraNet and 8.7–14.98 ms on Minimal API. The earlier missing-post 404 allocation outlier did not reproduce. The three pairs showed savings of 616–683 B/request.

**Retest decision.** Complete six pairs with three more trials starting in the reverse order, keeping the same code, workload and durations. Report all six together to give each order equal weight. The command below continues from pair 4.

```sh
FIRST_PAIR=4 scripts/run-pairs.sh m62-correction 6 policy
python3 benchmarks/summarize_pairs.py docs/evidence/m62-correction/policy-*.txt
```

| Policy route | Throughput vs Minimal API | P99 ratio | Median allocation delta |
|---|---:|---:|---:|
| Owner edit 200 | 101.2% (98.3–111.0%) | 0.955× (0.706–1.089) | −308 B |
| Non-owner denial 403 | 100.5% (96.1–103.1%) | 1.000× (0.905–1.104) | −410 B |
| Anonymous 401 | 100.5% (92.2–102.4%) | 0.992× (0.913–1.114) | −320 B |
| Missing post 404 | 101.4% (93.3–103.3%) | 1.012× (0.914–1.059) | −688 B |

All [six policy pairs](../evidence/m62-correction/) completed with zero unexpected errors. Anonymous denials were slower in all three forward runs and faster in all three reversed runs. Treat the median as parity. The 404 path saved 616–768 B/request across the six pairs.

**Decision — continue to M7.** The reproduced failures are covered, both sample contracts pass, and the median performance gates pass on all ten retested workloads. Keep the public binding boundary and final-value checks. Strict query binding remains provisional pending a second compatible application. Reopen this decision if a supported non-nullable member reaches an action as null or a query can alter a non-public property.

**Update, 14 December 2026.** The provisional status of strict query binding was lifted after a [second strict consumer](2026-12-14-query-binding-second-consumer.md).
