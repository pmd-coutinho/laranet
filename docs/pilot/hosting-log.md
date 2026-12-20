# LaraNet M8 Pilot — Hosting Log

This log records every hosting-related change, operational adjustment, or incident during the M8 pilot preparation, dress rehearsal, and 4-week live run.

**Scope of hosting entries:** signals (`SIGTERM`/`SIGINT`), graceful shutdown, Kestrel binding/lifecycle, worker lifecycle, structured logging, configuration (`.env` / environment), and systemd deployment.

**M8 decision rule (proposed, to agree):** treat hosting work as *recurring* when the live-run log shows more than one unplanned hosting change in any two-week period.

## Entry Template (for the 4-week live run)

| Date (UTC) | Phase | Category | Unplanned? | Time spent | Summary | Generic Host would have provided it? | Action / Follow-up |
| --- | --- | --- | --- | --- | --- | --- | --- |
| YYYY-MM-DD | Live | Shutdown / Signals / Worker / Logging / Config / Deploy | Yes / No | X min | What happened or changed | Yes / Partial / No (brief reason) | PR / config / runbook update |

## Preparation and Dress Rehearsal Entries (2026-12-20)

| Date (UTC) | Phase | Category | Unplanned? | Time spent | Summary | Generic Host would have provided it? | Action / Follow-up |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 2026-12-20 | Prep | Config / Shutdown / Binding | No (planned) | 45 min | Added `ServerOptions` (`BindAddress`, `ShutdownTimeout`, loopback-only `DiagnosticsPort`/`DiagnosticsKernel`) to `ServerBootstrap` and `Application.RunAsync` so production binds cleanly and isolates `/health` and `/_diagnostics/metrics` on loopback. | Partial — Generic Host configures Kestrel endpoints and `HostOptions.ShutdownTimeout` out of the box, but isolating diagnostics routes to a separate loopback pipeline still requires explicit routing/filtering. | Covered by `PilotHostingM8Tests` and documented in `docs/guide/configuration-and-hosting.md`. |
| 2026-12-20 | Prep | Telemetry / Logging | No (planned) | 40 min | Added opt-in `System.Diagnostics.Metrics.Meter` (`"LaraNet"`) in `HttpKernel` and `Worker`, plus `PilotMetricsCollector` for loopback `/_diagnostics/metrics` snapshots. | Partial — Generic Host provides built-in `Microsoft.AspNetCore.Hosting` and Kestrel meters; custom queue-worker and notification delivery-delay meters would still be framework/app code. | Covered by `LaraNetMetricsM8Tests`. |
| 2026-12-20 | Rehearsal (smoke) | Worker / Retries | Yes (caught in 60 s smoke) | 15 min | During the 60 s smoke test's 10 s SMTP outage, 4 notifications were dead-lettered because M5's test default `BaseRetryDelay = 250 ms` yielded `[1, 1, 1, 2]` s (5 s total retry window). Exposed `LARANET_WORKER_BASE_RETRY_DELAY_SECONDS=5` (`[5, 10, 20, 40]` = 75 s retry window) while keeping 250 ms default for existing tests. | No — queue retry backoff is application/queue configuration, not a Generic Host feature. | Re-ran 60 s smoke test: 115/115 delivered, 0 failed. Updated `docs/pilot/.env.example`. |
| 2026-12-20 | Rehearsal (setup) | Deploy (systemd) | Yes (setup) | 15 min | Systemd user unit with `PrivateTmp=true` could not `chdir` to a `/tmp` scratch directory, and `CPUAffinity=0-7 10-15` replaced an external `taskset` wrapper for portability on NixOS. | No — Linux systemd unit hardening and scratch paths are OS packaging concerns. | Moved rehearsal scratch under `$HOME/.cache`; kept `PrivateTmp=true` and `NoNewPrivileges=true` active. |
| 2026-12-20 | Dress rehearsal (2 h) | Signals / Shutdown / Worker | No (drills) | 0 min unplanned | Ran 2-hour dress rehearsal at 50 req/s (359,984 HTTP requests, 14,385 published posts) with 4 drills: planned deploy (`restart_ms=744`), 60 s SMTP outage, 45 s SMTP timeout (`MAIL_TIMEOUT=10`), and mid-delivery `SIGTERM` restart under 1500 ms SMTP latency (`restart_ms=7033`). Zero unplanned hosting incidents, zero 5xx responses, flat heap (14.11 MB median), 14,385/14,385 delivered with 0 missing and 0 duplicates. | N/A — raw Kestrel graceful shutdown and worker lifecycle handled all 4 drills cleanly. | Ready for owner handover to 4-week live run. |

## Summary (Pre-Live)

- **Planned hosting build-out for M8:** 85 min total (`ServerOptions` + `"LaraNet"` `Meter`).
- **Unplanned hosting incidents during the 2-hour dress rehearsal:** **0**.
- **Unplanned adjustments during setup/smoke:** 2 (30 min total — neither would have been prevented by the ASP.NET Core Generic Host).
