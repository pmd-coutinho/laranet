# Evidence

Raw results behind the [decision records](../decisions/): load-runner logs, benchmark summaries, review findings, test and publish logs. Each folder belongs to one milestone; the decision record explains what was measured and what was decided. The files are kept as they were produced, so paths inside them are those of the time (`LaraNet.PoC/`, `src/PoC.App`).

Kinds: **Benchmarks** are paired load runs and their summaries (see [Comparison rules](../../ROADMAP.md#comparison-rules)); **Review** is an independent review's findings and its verification; **Evidence** is anything else a decision cites (test logs, publish logs, developer transcripts, sample apps).

| Folder | Kind | Files | Entry point | Decision record |
|---|---|---|---|---|
| [backlog-macos](backlog-macos/environment.md) | Evidence | 1 | The macOS machine and setup of the deferred M12–M18 benchmark batch | [2026-12-15-m12-broadcasting](../decisions/2026-12-15-m12-broadcasting.md) |
| [m1](m1/) | Evidence | 8 |  | [2026-12-13-m1-persistent-posts](../decisions/2026-12-13-m1-persistent-posts.md) |
| [m1-retest](m1-retest/) | Benchmarks | 9 |  | [2026-12-13-m1-persistent-posts](../decisions/2026-12-13-m1-persistent-posts.md) |
| [m2](m2/) | Evidence | 10 |  | [2026-12-13-m2-form-requests](../decisions/2026-12-13-m2-form-requests.md) |
| [m2-json](m2-json/) | Evidence | 10 |  | [2026-12-13-m2-form-requests](../decisions/2026-12-13-m2-form-requests.md) |
| [m3](m3/) | Evidence | 10 |  | [2026-12-13-m3-data-access](../decisions/2026-12-13-m3-data-access.md) |
| [m3-comparison](m3-comparison/summary.md) | Benchmarks | 15 | Three-way PostgreSQL comparison | [2026-12-13-m3-data-access](../decisions/2026-12-13-m3-data-access.md) |
| [m3-retest](m3-retest/README.md) | Benchmarks | 28 | M3 retest evidence: helper publishing at 32 workers | [2026-12-13-m3-data-access](../decisions/2026-12-13-m3-data-access.md) |
| [m3-rev2](m3-rev2/) | Review | 9 |  | [2026-12-13-m3-data-access](../decisions/2026-12-13-m3-data-access.md) |
| [m3-review](m3-review/) | Review | 12 |  | [2026-12-13-m3-data-access](../decisions/2026-12-13-m3-data-access.md) |
| [m4](m4/) | Evidence | 13 |  | [2026-12-14-m4-access-policies](../decisions/2026-12-14-m4-access-policies.md) |
| [m5](m5/) | Evidence | 11 |  | [2026-12-14-m5-publish-notify](../decisions/2026-12-14-m5-publish-notify.md) |
| [m5-backlog](m5-backlog/summary.md) | Benchmarks | 8 | M5 notification backlog follow-up | [2026-12-14-m5-publish-notify](../decisions/2026-12-14-m5-publish-notify.md) |
| [m5-review](m5-review/summary.md) | Review | 11 | M5 review retest | [2026-12-14-m5-publish-notify](../decisions/2026-12-14-m5-publish-notify.md) |
| [m6](m6/) | Evidence | 39 |  | [2026-12-14-m6-second-application](../decisions/2026-12-14-m6-second-application.md) |
| [m6.1](m6.1/) | Evidence | 36 |  | [2026-12-14-m6.1-developer-experience](../decisions/2026-12-14-m6.1-developer-experience.md) |
| [m6.2](m6.2/) | Evidence | 35 |  | [2026-12-14-m6.2-developer-experience](../decisions/2026-12-14-m6.2-developer-experience.md) |
| [m7](m7/) | Evidence | 23 |  | [2026-12-14-m7-pilot](../decisions/2026-12-14-m7-pilot.md) |
| [m9-bench](m9-bench/README.md) | Benchmarks | 61 | M9 benchmark evidence | [2026-12-14-m9-browser-foundations](../decisions/2026-12-14-m9-browser-foundations.md) |
| [m9-review](m9-review/) | Review | 1 |  | [2026-12-14-m9-browser-foundations](../decisions/2026-12-14-m9-browser-foundations.md) |
| [m10-bench](m10-bench/README.md) | Benchmarks | 35 | M10 benchmark evidence: Blade views against Razor Pages | [2026-12-14-m10-blade-views](../decisions/2026-12-14-m10-blade-views.md) |
| [m10-blade](m10-blade/) | Evidence | 12 |  | [2026-12-14-m10-blade-views](../decisions/2026-12-14-m10-blade-views.md) |
| [m10-review](m10-review/) | Review | 2 |  | [2026-12-14-m10-blade-views](../decisions/2026-12-14-m10-blade-views.md) |
| [m11-bench](m11-bench/README.md) | Benchmarks | 48 | M11 benchmark evidence: the JSON API before and after Inertia | [2026-12-15-m11-inertia](../decisions/2026-12-15-m11-inertia.md) |
| [m11-review](m11-review/) | Review | 1 |  | [2026-12-15-m11-inertia](../decisions/2026-12-15-m11-inertia.md) |
| [m12-bench](m12-bench/README.md) | Benchmarks | 44 | M12 benchmark evidence: the Linux partial run (JSON API, soak smoke tests) and the [macOS run](m12-bench/macos/README.md) (soak against Reverb, heap dumps) | [2026-12-15-m12-broadcasting](../decisions/2026-12-15-m12-broadcasting.md) |
| [m12-broadcasting](m12-broadcasting/) | Evidence | 2 |  | [2026-12-15-m12-broadcasting](../decisions/2026-12-15-m12-broadcasting.md) |
| [m12-review](m12-review/) | Review | 12 |  | [2026-12-15-m12-broadcasting](../decisions/2026-12-15-m12-broadcasting.md) |
| [m13-bench](m13-bench/macos/README.md) | Benchmarks | 10 | M13 benchmark evidence (macOS): cache operations, the cached post list and the stampede check | [2026-12-15-m13-cache](../decisions/2026-12-15-m13-cache.md) |
| [m13-cache](m13-cache/) | Evidence | 4 |  | [2026-12-15-m13-cache](../decisions/2026-12-15-m13-cache.md) |
| [m13-review](m13-review/) | Review | 1 |  | [2026-12-15-m13-cache](../decisions/2026-12-15-m13-cache.md) |
| [m14-bench](m14-bench/macos/README.md) | Benchmarks | 11 | M14 benchmark evidence (macOS): translated pages and lookups | [2026-12-15-m14-localization](../decisions/2026-12-15-m14-localization.md) |
| [m14-lang](m14-lang/) | Evidence | 2 |  | [2026-12-15-m14-localization](../decisions/2026-12-15-m14-localization.md) |
| [m14-review](m14-review/) | Review | 1 |  | [2026-12-15-m14-localization](../decisions/2026-12-15-m14-localization.md) |
| [m15-review](m15-review/) | Review | 1 |  | [2026-12-15-m15-validation](../decisions/2026-12-15-m15-validation.md) |
| [m16-queues](m16-queues/) | Evidence | 2 |  | [2026-12-15-m16-queues](../decisions/2026-12-15-m16-queues.md) |
| [m16-review](m16-review/) | Review | 4 |  | [2026-12-15-m16-queues](../decisions/2026-12-15-m16-queues.md) |
| [m17-auth](m17-auth/) | Evidence | 2 |  | [2026-12-15-m17-auth](../decisions/2026-12-15-m17-auth.md) |
| [m17-phase2](m17-phase2/) | Evidence | 5 |  | [2026-12-15-m17-auth](../decisions/2026-12-15-m17-auth.md) |
| [m17-review](m17-review/) | Review | 2 |  | [2026-12-15-m17-auth](../decisions/2026-12-15-m17-auth.md) |
| [m18-mail](m18-mail/) | Evidence | 2 |  | [2026-12-15-m18-mail](../decisions/2026-12-15-m18-mail.md) |
| [m18-review](m18-review/) | Review | 1 |  | [2026-12-15-m18-mail](../decisions/2026-12-15-m18-mail.md) |
| [m19-review](m19-review/) | Review | 4 |  | [2026-12-15-m19-testing](../decisions/2026-12-15-m19-testing.md) |
| [m19-testing](m19-testing/) | Evidence | 8 |  | [2026-12-15-m19-testing](../decisions/2026-12-15-m19-testing.md) |
| [m62-correction](m62-correction/) | Evidence | 12 |  | [2026-12-14-m62-correction](../decisions/2026-12-14-m62-correction.md) |
| [native-aot](native-aot/) | Evidence | 8 |  | [2026-12-14-native-aot](../decisions/2026-12-14-native-aot.md) |
| [query-binding-second-consumer](query-binding-second-consumer/) | Evidence | 3 |  | [2026-12-14-query-binding-second-consumer](../decisions/2026-12-14-query-binding-second-consumer.md) |
