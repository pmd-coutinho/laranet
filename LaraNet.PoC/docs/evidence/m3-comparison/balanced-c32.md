# Three-way PostgreSQL comparison

Each ratio and delta shows the median and range across 6 rotations. Ratios divide each
LaraNet measurement by Minimal API in the same rotation. Allocation deltas
subtract Minimal API from LaraNet. Absolute allocations are separate medians.

| Workers | Scenario | LaraNet mode | Throughput | P99 | Extra B/req | B/req, LaraNet / Minimal |
|---:|---|---|---:|---:|---:|---:|
| 32 | M3 1a (published lookup hit 200) | direct | 98.7% (94.0% to 102.0%) | 1.023× (0.965× to 1.175×) | +146 (-200 to +312) | 14,840 / 14,692 |
| 32 | M3 1a (published lookup hit 200) | helper | 99.4% (92.0% to 102.1%) | 1.013× (0.948× to 1.191×) | +170 (-185 to +356) | 14,819 / 14,692 |
| 32 | M3 1b (published lookup miss 404) | direct | 100.6% (89.9% to 102.0%) | 1.015× (1.004× to 1.270×) | -261 (-506 to -163) | 13,890 / 14,133 |
| 32 | M3 1b (published lookup miss 404) | helper | 99.5% (92.3% to 106.6%) | 1.049× (0.542× to 1.212×) | -232 (-571 to -25) | 13,874 / 14,133 |
| 32 | M3 2 (posts page w/ author, size=20) | direct | 100.3% (92.4% to 101.3%) | 1.036× (0.892× to 1.156×) | +256 (+4 to +1007) | 37,648 / 37,439 |
| 32 | M3 2 (posts page w/ author, size=20) | helper | 98.1% (93.5% to 101.7%) | 0.996× (0.869× to 1.451×) | +390 (-152 to +785) | 37,762 / 37,439 |
| 32 | M3 3 (publish + event tx 200) | direct | 101.4% (99.7% to 102.8%) | 0.978× (0.828× to 1.255×) | +346 (-130 to +614) | 43,857 / 43,534 |
| 32 | M3 3 (publish + event tx 200) | helper | 98.3% (90.3% to 101.7%) | 1.143× (0.850× to 1.392×) | +493 (+345 to +999) | 44,107 / 43,534 |
