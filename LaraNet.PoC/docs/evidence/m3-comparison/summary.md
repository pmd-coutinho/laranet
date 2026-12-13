# Three-way PostgreSQL comparison

Each ratio and delta shows the median and range across 3 rotations. Ratios divide each
LaraNet measurement by Minimal API in the same rotation. Allocation deltas
subtract Minimal API from LaraNet. Absolute allocations are separate medians.

| Workers | Scenario | LaraNet mode | Throughput | P99 | Extra B/req | B/req, LaraNet / Minimal |
|---:|---|---|---:|---:|---:|---:|
| 16 | M3 1a (published lookup hit 200) | direct | 100.3% (97.6% to 104.3%) | 0.979× (0.856× to 1.190×) | +132 (+52 to +209) | 14,722 / 14,624 |
| 16 | M3 1a (published lookup hit 200) | helper | 99.8% (99.7% to 103.7%) | 1.054× (0.833× to 1.124×) | +101 (+60 to +123) | 14,709 / 14,624 |
| 16 | M3 1b (published lookup miss 404) | direct | 101.9% (100.5% to 102.2%) | 0.966× (0.901× to 1.025×) | -220 (-327 to -186) | 13,877 / 14,100 |
| 16 | M3 1b (published lookup miss 404) | helper | 100.3% (97.6% to 100.4%) | 0.964× (0.961× to 1.098×) | -267 (-303 to -258) | 13,835 / 14,100 |
| 16 | M3 2 (posts page w/ author, size=20) | direct | 99.8% (99.5% to 101.7%) | 1.006× (0.921× to 1.078×) | -22 (-229 to +191) | 37,532 / 37,549 |
| 16 | M3 2 (posts page w/ author, size=20) | helper | 99.0% (94.4% to 101.8%) | 1.118× (0.929× to 1.241×) | +114 (-49 to +743) | 37,749 / 37,549 |
| 16 | M3 3 (publish + event tx 200) | direct | 100.1% (98.9% to 101.9%) | 1.043× (0.912× to 1.117×) | +126 (-118 to +373) | 43,647 / 43,521 |
| 16 | M3 3 (publish + event tx 200) | helper | 98.9% (97.1% to 99.8%) | 1.517× (1.064× to 1.608×) | +450 (+236 to +641) | 43,980 / 43,521 |
| 32 | M3 1a (published lookup hit 200) | direct | 100.6% (96.2% to 101.9%) | 1.009× (0.965× to 1.032×) | +124 (+112 to +312) | 14,848 / 14,718 |
| 32 | M3 1a (published lookup hit 200) | helper | 99.5% (98.8% to 102.1%) | 0.996× (0.948× to 1.094×) | +135 (+71 to +356) | 14,796 / 14,718 |
| 32 | M3 1b (published lookup miss 404) | direct | 100.8% (100.7% to 102.0%) | 1.009× (1.004× to 1.021×) | -199 (-263 to -163) | 13,913 / 14,112 |
| 32 | M3 1b (published lookup miss 404) | helper | 98.5% (95.5% to 101.1%) | 1.074× (1.001× to 1.159×) | -205 (-258 to -25) | 13,875 / 14,112 |
| 32 | M3 2 (posts page w/ author, size=20) | direct | 100.8% (100.5% to 101.3%) | 0.984× (0.892× to 1.088×) | +421 (+4 to +1007) | 37,603 / 37,182 |
| 32 | M3 2 (posts page w/ author, size=20) | helper | 99.3% (96.6% to 101.7%) | 0.982× (0.869× to 1.332×) | +654 (+445 to +785) | 37,967 / 37,182 |
| 32 | M3 3 (publish + event tx 200) | direct | 102.4% (100.8% to 102.8%) | 0.992× (0.963× to 1.255×) | +555 (+397 to +614) | 43,968 / 43,513 |
| 32 | M3 3 (publish + event tx 200) | helper | 97.5% (90.3% to 101.2%) | 1.298× (1.289× to 1.392×) | +677 (+401 to +999) | 44,190 / 43,513 |
