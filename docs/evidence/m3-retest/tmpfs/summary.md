# M3 retest summary: tmpfs (laranet-pg-ram)

Runs: 12 (0 failed). 32 workers, pool 32, publish only, 10 s warmup + 30 s measurement per host. Ratios divide LaraNet by Minimal API in the same run.

## Per run

| Run | Order | Load 1m | Minimal req/s | Minimal P99 ms | Direct thr | Direct P99 | Direct ΔB | Helper thr | Helper P99 | Helper ΔB | Helper/direct P99 |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| publish-c32-run01-r0 | minimal → direct → helper | 1.74 | 14,225 | 3.56 | 100.3% | 0.986× | -172 | 96.6% | 1.095× | +29 | 1.111× |
| publish-c32-run02-r0-rev | helper → direct → minimal | 1.78 | 13,109 | 4.17 | 108.1% | 0.844× | -254 | 109.4% | 0.841× | +211 | 0.996× |
| publish-c32-run03-r1 | direct → helper → minimal | 1.63 | 13,296 | 4.08 | 108.1% | 0.843× | +148 | 106.8% | 0.859× | +477 | 1.018× |
| publish-c32-run04-r1-rev | minimal → helper → direct | 1.70 | 14,359 | 3.47 | 92.2% | 1.173× | -12 | 98.9% | 1.010× | +905 | 0.861× |
| publish-c32-run05-r2 | helper → minimal → direct | 1.86 | 13,992 | 3.64 | 93.1% | 1.154× | +109 | 102.4% | 0.956× | +324 | 0.828× |
| publish-c32-run06-r2-rev | direct → minimal → helper | 1.96 | 14,173 | 3.54 | 101.1% | 0.980× | +278 | 92.0% | 1.184× | +307 | 1.208× |
| publish-c32-run07-r0 | minimal → direct → helper | 1.99 | 14,290 | 3.56 | 99.4% | 0.976× | +535 | 91.1% | 1.195× | +434 | 1.225× |
| publish-c32-run08-r0-rev | helper → direct → minimal | 1.93 | 12,976 | 4.24 | 109.9% | 0.826× | +92 | 110.1% | 0.827× | +503 | 1.001× |
| publish-c32-run09-r1 | direct → helper → minimal | 1.98 | 13,002 | 4.18 | 110.5% | 0.827× | +132 | 108.7% | 0.850× | +362 | 1.028× |
| publish-c32-run10-r1-rev | minimal → helper → direct | 1.82 | 14,351 | 3.44 | 90.8% | 1.213× | -253 | 98.9% | 1.011× | +265 | 0.833× |
| publish-c32-run11-r2 | helper → minimal → direct | 1.86 | 14,185 | 3.52 | 92.3% | 1.172× | +150 | 100.9% | 0.991× | +582 | 0.845× |
| publish-c32-run12-r2-rev | direct → minimal → helper | 1.88 | 14,117 | 3.52 | 101.4% | 0.984× | +61 | 91.6% | 1.193× | +331 | 1.213× |

## Medians and ranges

Forward runs are r0, r1, r2; reversed runs are r0-rev, r1-rev, r2-rev.

| Host | Runs | Throughput vs Minimal | P99 vs Minimal | Δ B/req vs Minimal |
|---|---|---:|---:|---:|
| direct | all (12) | 100.7% (90.8% to 110.5%) | 0.982× (0.826× to 1.213×) | +100 (-254 to +535) |
| direct | forward (6) | 99.8% (92.3% to 110.5%) | 0.981× (0.827× to 1.172×) | +140 (-172 to +535) |
| direct | reversed (6) | 101.2% (90.8% to 109.9%) | 0.982× (0.826× to 1.213×) | +24 (-254 to +278) |
| helper | all (12) | 99.9% (91.1% to 110.1%) | 1.001× (0.827× to 1.195×) | +347 (+29 to +905) |
| helper | forward (6) | 101.6% (91.1% to 108.7%) | 0.973× (0.850× to 1.195×) | +398 (+29 to +582) |
| helper | reversed (6) | 98.9% (91.6% to 110.1%) | 1.010× (0.827× to 1.193×) | +319 (+211 to +905) |

Helper/direct P99: 1.009× (0.828× to 1.225×).

### Order effect

| Host | Ran before Minimal: P99 vs Minimal | Ran after Minimal: P99 vs Minimal |
|---|---:|---:|
| direct | 0.844× (0.826× to 0.984×) (6) | 1.163× (0.976× to 1.213×) (6) |
| helper | 0.854× (0.827× to 0.991×) (6) | 1.140× (1.010× to 1.195×) (6) |

| Position in run | Host P99, median (range) ms |
|---|---:|
| 1 | 3.48 (3.44 to 3.56) |
| 2 | 3.51 (3.47 to 3.64) |
| 3 | 4.18 (3.90 to 4.25) |

## Database timing (per host run, median and range over all host runs)

| Measure | Value |
|---|---:|
| Request P50 ms | 2.19 (2.16 to 2.37) |
| Request mean ms | 2.26 (2.22 to 2.47) |
| Request P99 ms | 3.52 (3.44 to 4.25) |
| Command time per request ms (5 commands, excl. COMMIT) | 1.62 (1.60 to 1.77) |
| Pool wait per request ms | 0.00 (0.00 to 0.00) |
| Command P99 ms | 0.99 (0.96 to 1.10) |
| Command P99.9 ms | 1.51 (1.42 to 1.71) |
| Commit probe P50 ms | 0.27 (0.26 to 0.30) |
| Commit probe P99 ms | 1.27 (1.13 to 1.45) |
| Commit probe P50 / request mean | 11.8% (11.6% to 12.2%) |
| Slow requests: one contained command ≥ half latency | 15.5% (4.9% to 22.4%) |
| All requests: one contained command ≥ half latency | 6.9% (5.5% to 7.9%) |
| Slow requests: median longest contained command ms | 1.49 (1.39 to 1.77) |
| All requests: median longest contained command ms | 0.80 (0.78 to 0.86) |
| Slow requests: median slowest overlapping commit probe ms | 0.39 (0.30 to 0.74) |
| All requests: median slowest overlapping commit probe ms | 0.28 (0.25 to 0.31) |
| ρ over 250 ms bins: request P99 vs command P99 | 0.44 (0.24 to 0.81) |
| ρ over 250 ms bins: request P99 vs slowest commit probe | 0.32 (0.16 to 0.43) |
| Dropped command records | 0 (0 to 0) |

Across 36 host runs, ρ(request P99, commit probe P99) = 0.46; ρ(request P99, command P99.9) = 0.92.
Across 12 runs, ρ(helper/Minimal P99, helper/Minimal commit probe P99) = 0.24; ρ(helper/Minimal P99, helper/Minimal command P99.9) = 0.96.
