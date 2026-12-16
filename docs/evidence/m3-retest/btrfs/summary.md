# M3 retest summary: btrfs (laranet-pg)

Runs: 12 (0 failed). 32 workers, pool 32, publish only, 10 s warmup + 30 s measurement per host. Ratios divide LaraNet by Minimal API in the same run.

## Per run

| Run | Order | Load 1m | Minimal req/s | Minimal P99 ms | Direct thr | Direct P99 | Direct ΔB | Helper thr | Helper P99 | Helper ΔB | Helper/direct P99 |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| publish-c32-run01-r0 | minimal → direct → helper | 1.94 | 2,078 | 27.26 | 100.9% | 1.036× | +241 | 93.8% | 1.075× | +555 | 1.038× |
| publish-c32-run02-r0-rev | helper → direct → minimal | 1.73 | 2,043 | 26.12 | 98.5% | 1.049× | +155 | 100.5% | 0.999× | +453 | 0.953× |
| publish-c32-run03-r1 | direct → helper → minimal | 1.79 | 2,202 | 25.03 | 94.2% | 1.109× | +107 | 98.6% | 1.016× | +467 | 0.916× |
| publish-c32-run04-r1-rev | minimal → helper → direct | 1.77 | 2,136 | 26.81 | 100.4% | 1.064× | -238 | 93.3% | 1.027× | +77 | 0.966× |
| publish-c32-run05-r2 | helper → minimal → direct | 1.86 | 2,173 | 25.48 | 94.6% | 1.097× | -282 | 97.1% | 1.035× | +196 | 0.943× |
| publish-c32-run06-r2-rev | direct → minimal → helper | 1.61 | 2,164 | 26.00 | 103.3% | 1.002× | +4398 | 92.1% | 1.003× | +622 | 1.001× |
| publish-c32-run07-r0 | minimal → direct → helper | 1.61 | 2,091 | 25.92 | 98.5% | 1.087× | -485 | 97.4% | 1.032× | -55 | 0.949× |
| publish-c32-run08-r0-rev | helper → direct → minimal | 1.79 | 2,194 | 25.10 | 95.2% | 1.117× | +3141 | 99.8% | 0.986× | +327 | 0.882× |
| publish-c32-run09-r1 | direct → helper → minimal | 1.65 | 2,232 | 25.09 | 97.6% | 1.017× | +196 | 92.3% | 1.072× | +373 | 1.055× |
| publish-c32-run10-r1-rev | minimal → helper → direct | 1.99 | 2,139 | 27.50 | 104.9% | 0.869× | +511 | 102.5% | 0.921× | +409 | 1.060× |
| publish-c32-run11-r2 | helper → minimal → direct | 1.85 | 2,154 | 25.96 | 99.5% | 1.000× | +367 | 94.5% | 1.066× | +408 | 1.066× |
| publish-c32-run12-r2-rev | direct → minimal → helper | 1.68 | 2,273 | 24.41 | 93.3% | 1.045× | -113 | 89.9% | 1.154× | +423 | 1.105× |

## Medians and ranges

Forward runs are r0, r1, r2; reversed runs are r0-rev, r1-rev, r2-rev.

| Host | Runs | Throughput vs Minimal | P99 vs Minimal | Δ B/req vs Minimal |
|---|---|---:|---:|---:|
| direct | all (12) | 98.5% (93.3% to 104.9%) | 1.047× (0.869× to 1.117×) | +175 (-485 to +4398) |
| direct | forward (6) | 98.1% (94.2% to 100.9%) | 1.062× (1.000× to 1.109×) | +152 (-485 to +367) |
| direct | reversed (6) | 99.4% (93.3% to 104.9%) | 1.047× (0.869× to 1.117×) | +333 (-238 to +4398) |
| helper | all (12) | 95.8% (89.9% to 102.5%) | 1.030× (0.921× to 1.154×) | +409 (-55 to +622) |
| helper | forward (6) | 95.8% (92.3% to 98.6%) | 1.050× (1.016× to 1.075×) | +391 (-55 to +555) |
| helper | reversed (6) | 96.5% (89.9% to 102.5%) | 1.001× (0.921× to 1.154×) | +416 (+77 to +622) |

Helper/direct P99: 0.983× (0.882× to 1.105×).

### Order effect

| Host | Ran before Minimal: P99 vs Minimal | Ran after Minimal: P99 vs Minimal |
|---|---:|---:|
| direct | 1.047× (1.002× to 1.117×) (6) | 1.050× (0.869× to 1.097×) (6) |
| helper | 1.025× (0.986× to 1.072×) (6) | 1.030× (0.921× to 1.154×) (6) |

| Position in run | Host P99, median (range) ms |
|---|---:|
| 1 | 26.24 (24.74 to 27.76) |
| 2 | 26.45 (24.41 to 28.24) |
| 3 | 26.10 (23.92 to 29.31) |

## Database timing (per host run, median and range over all host runs)

| Measure | Value |
|---|---:|
| Request P50 ms | 15.28 (14.63 to 16.64) |
| Request mean ms | 15.13 (14.08 to 16.41) |
| Request P99 ms | 26.11 (23.92 to 29.31) |
| Command time per request ms (5 commands, excl. COMMIT) | 4.91 (4.53 to 5.39) |
| Pool wait per request ms | 0.00 (0.00 to 0.00) |
| Command P99 ms | 4.05 (3.71 to 4.45) |
| Command P99.9 ms | 6.32 (5.54 to 6.87) |
| Commit probe P50 ms | 8.64 (8.37 to 9.05) |
| Commit probe P99 ms | 16.13 (14.21 to 19.33) |
| Commit probe P50 / request mean | 57.4% (54.3% to 60.3%) |
| Slow requests: one contained command ≥ half latency | 2.0% (0.0% to 10.3%) |
| All requests: one contained command ≥ half latency | 0.2% (0.0% to 0.7%) |
| Slow requests: median longest contained command ms | 4.81 (3.85 to 5.70) |
| All requests: median longest contained command ms | 2.75 (2.53 to 3.12) |
| Slow requests: median slowest overlapping commit probe ms | 12.51 (10.39 to 18.29) |
| All requests: median slowest overlapping commit probe ms | 8.81 (8.50 to 9.14) |
| ρ over 250 ms bins: request P99 vs command P99 | 0.60 (0.48 to 0.70) |
| ρ over 250 ms bins: request P99 vs slowest commit probe | 0.55 (0.39 to 0.65) |
| Dropped command records | 0 (0 to 0) |

Across 36 host runs, ρ(request P99, commit probe P99) = 0.79; ρ(request P99, command P99.9) = 0.49.
Across 12 runs, ρ(helper/Minimal P99, helper/Minimal commit probe P99) = 0.75; ρ(helper/Minimal P99, helper/Minimal command P99.9) = 0.56.
