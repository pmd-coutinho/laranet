# Three-way PostgreSQL comparison

Each ratio and delta shows the median and range across 6 rotations. Ratios divide each
LaraNet measurement by Minimal API in the same rotation. Allocation deltas
subtract Minimal API from LaraNet. Absolute allocations are separate medians.

| Workers | Scenario | LaraNet mode | Throughput | P99 | Extra B/req | B/req, LaraNet / Minimal |
|---:|---|---|---:|---:|---:|---:|
| 16 | M3 1a (published lookup hit 200) | direct | 100.7% (97.6% to 104.3%) | 1.000× (0.856× to 1.190×) | +112 (+52 to +375) | 14,720 / 14,622 |
| 16 | M3 1a (published lookup hit 200) | helper | 99.7% (97.0% to 103.7%) | 1.020× (0.833× to 1.138×) | +128 (+60 to +135) | 14,728 / 14,622 |
| 16 | M3 1b (published lookup miss 404) | direct | 101.5% (99.8% to 104.3%) | 0.972× (0.901× to 1.079×) | -225 (-327 to +59) | 13,876 / 14,098 |
| 16 | M3 1b (published lookup miss 404) | helper | 100.4% (97.6% to 102.9%) | 0.963× (0.940× to 1.098×) | -245 (-303 to -197) | 13,840 / 14,098 |
| 16 | M3 2 (posts page w/ author, size=20) | direct | 100.1% (99.5% to 101.7%) | 1.003× (0.921× to 1.078×) | +147 (-229 to +797) | 37,568 / 37,403 |
| 16 | M3 2 (posts page w/ author, size=20) | helper | 100.0% (94.4% to 101.8%) | 1.055× (0.928× to 1.241×) | +457 (-49 to +743) | 37,763 / 37,403 |
| 16 | M3 3 (publish + event tx 200) | direct | 100.4% (98.9% to 101.9%) | 1.070× (0.879× to 1.254×) | +220 (-118 to +723) | 43,755 / 43,607 |
| 16 | M3 3 (publish + event tx 200) | helper | 100.2% (97.1% to 104.8%) | 1.094× (0.749× to 1.608×) | +430 (+236 to +985) | 44,089 / 43,607 |
