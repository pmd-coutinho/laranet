# M12 Linux benchmarks — Broadcasting 10-minute soak against Reverb

- **Date:** 2026-12-20
- **Revision:** `8aec77a` (code under `src/` unchanged from M27 HEAD)
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores, 36 MiB L3 cache; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404` / runtime `10.0.15`, Release builds. See [`docs/evidence/linux-bench/environment.md`](../../linux-bench/environment.md).
- **Pre-run machine state:** [`pre-run-load.txt`](pre-run-load.txt). `MAX_LOAD=4` waited until the 1-minute load dropped below 4 before every target (`3.81`, `1.95`, `1.27`, `1.64`, `1.62` at the five starts).
- **CPU pinning:** server pinned to P-cores `0-7,10-15`; soak client pinned to E-cores `16-31`; all builds pinned to `0-7,10-31`.
- **Harness & targets:** [`scripts/bench/run-m12-soak.sh`](../../../../scripts/bench/run-m12-soak.sh) with `TARGETS="reverb laranet-aot laranet-r2r laranet-wks laranet"`, `SOCKETS=900`, `CHANNELS=10`, `RATE=10` events/s, `MINUTES=10` (540,180 expected deliveries per run).
  - `reverb`: Laravel Reverb `1.15.0` (`conformance/laravel-reverb`, Laravel `13.46.0`) on PHP `8.4.28` from `nix shell nixpkgs#php84 nixpkgs#php84Packages.composer` (`StreamSelectLoop`, which caps below `FD_SETSIZE=1024`, hence `SOCKETS=900`).
  - `laranet-aot`: `tests/aot/LaraNet.Broadcasting.AotProof` published Native AOT (`linux-x64`, `nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib`, `DOTNET_gcServer=0`).
  - `laranet-r2r`: `benchmarks/LaraNet.BroadcastSoak` published ReadyToRun (`-p:PublishReadyToRun=true`, `DOTNET_gcServer=0`, `DOTNET_TieredCompilation=0`).
  - `laranet-wks`: `benchmarks/LaraNet.BroadcastSoak` JIT host with Workstation GC (`DOTNET_gcServer=0`).
  - `laranet`: `benchmarks/LaraNet.BroadcastSoak` JIT host with Server GC (`DOTNET_gcServer=1`, default DATAS).

## 1. 10-minute soak results (900 sockets, 10 channels, 10 events/s)

KiB = 1,024 B; MiB = 1,048,576 B. Per-connection delta RSS is `(RSS − idle RSS) / 900`, matching the macOS round's formula. Total end-of-soak RSS is reported alongside it because idle RSS differs markedly between PHP/Reverb (64.9 MiB) and Native AOT (11.7 MiB).

Raw logs: [`soak-console.txt`](soak-console.txt), [`reverb-soak.jsonl`](reverb-soak.jsonl), [`laranet-aot-soak.jsonl`](laranet-aot-soak.jsonl), [`laranet-r2r-soak.jsonl`](laranet-r2r-soak.jsonl), [`laranet-wks-soak.jsonl`](laranet-wks-soak.jsonl), [`laranet-soak.jsonl`](laranet-soak.jsonl), and the per-target `*-server.log` files.

| Server | Idle RSS | End RSS (min 10) | Settled delta / conn | Broadcast delta / conn (min 1 → 10) | Delivered | P50 | P90 | P99 | P99.9 | Server CPU |
|---|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| Reverb 1.15.0 (PHP 8.4) | 64.9 MiB | 84.2 MiB | 21.43 KiB | 21.91 → 21.91 KiB (flat) | 540,180 / 540,180 | 6.042 ms | 7.164 ms | 7.905 ms | 14.790 ms | 33.76 s |
| `laranet-aot` (Native AOT, WKS GC) | 11.7 MiB | 56.0 MiB | 24.22 KiB | 34.88 → 50.32 KiB (flat 34.9–35.3 min 1–3; +12.5 MiB step min 4–6; flat 49.5–50.3 min 6–10) | 540,180 / 540,180 | 1.742 ms | 1.994 ms | 2.185 ms | 11.159 ms | 25.09 s |
| `laranet-r2r` (ReadyToRun, TC=0, WKS GC) | 48.7 MiB | 99.1 MiB | 30.92 KiB | 41.55 → 57.27 KiB (flat 41.6–42.0 min 1–3; +12.8 MiB step min 4–6; flat 56.5–57.3 min 6–10) | 540,180 / 540,180 | 2.084 ms | 2.353 ms | 2.574 ms | 13.377 ms | 32.00 s |
| `laranet-wks` (JIT, WKS GC) | 45.5 MiB | 111.4 MiB | 35.15 KiB | 50.29 → 75.00 KiB (+13.3 MiB step min 4–6, then +1.9 KiB/conn/min drift) | 540,180 / 540,180 | 1.725 ms | 1.986 ms | 2.218 ms | 11.337 ms | 25.97 s |
| `laranet` (JIT, Server GC) | 46.9 MiB | 129.3 MiB | 35.02 KiB | 50.08 → 93.73 KiB (rising +4.8 KiB/conn/min through min 10) | 540,180 / 540,180 | 1.771 ms | 2.031 ms | 2.254 ms | 11.148 ms | 27.27 s |

Zero trigger errors, zero unexpected socket closes, and zero parse errors in all five runs.

### Ratios against Reverb 1.15.0 (Linux)

| Server | End total RSS | Settled delta / conn | Broadcast min 1 delta | Broadcast min 10 delta | P50 | P90 | P99 | P99.9 | CPU |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `laranet-aot` (Native AOT, WKS GC) | **0.66×** | **1.13×** | 1.59× | **2.30×** | **0.29×** | **0.28×** | **0.28×** | **0.75×** | **0.74×** |
| `laranet-r2r` (ReadyToRun, TC=0, WKS GC) | 1.18× | **1.44×** | 1.90× | **2.61×** | **0.34×** | **0.33×** | **0.33×** | **0.90×** | **0.95×** |
| `laranet-wks` (JIT, WKS GC) | 1.32× | 1.64× | 2.30× | **3.42×** | **0.29×** | **0.28×** | **0.28×** | **0.77×** | **0.77×** |
| `laranet` (JIT, Server GC) | 1.54× | 1.63× | 2.29× | **4.28×** | **0.29×** | **0.28×** | **0.29×** | **0.75×** | **0.81×** |

## 2. Minute-by-minute delta RSS trajectory (KiB / connection)

| Target | Settled | m1 | m2 | m3 | m4 | m5 | m6 | m7 | m8 | m9 | m10 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `reverb` | 21.4 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 |
| `laranet-aot` | 24.2 | 34.9 | 35.1 | 35.3 | 39.5 | 44.3 | 49.5 | 49.7 | 49.9 | 50.1 | 50.3 |
| `laranet-r2r` | 30.9 | 41.6 | 41.8 | 42.0 | 45.8 | 50.4 | 56.5 | 56.7 | 56.9 | 57.1 | 57.3 |
| `laranet-wks` | 35.2 | 50.3 | 51.8 | 52.2 | 56.0 | 61.3 | 67.3 | 67.6 | 69.3 | 70.1 | 75.0 |
| `laranet` | 35.0 | 50.1 | 55.1 | 60.8 | 65.7 | 70.7 | 75.4 | 80.2 | 86.2 | 90.0 | 93.7 |

## 3. Diagnosis of the Linux memory gap

All four LaraNet configurations beat Reverb by 3–3.6× on latency (P50 `0.29–0.34×`, P99 `0.28–0.33×`) and use less CPU (`0.74–0.95×`), and `laranet-aot`'s **total RSS** at minute 10 is **56.0 MiB vs Reverb's 84.2 MiB (0.66×)**. However, under the milestone's per-connection delta-RSS metric (`(RSS − idle RSS) / 900`), every LaraNet target exceeds `1.5×` Reverb on this Linux machine (`2.30×`–`4.28×`). The per-10s runtime diagnostics in `laranet-r2r-server.log`, `laranet-wks-server.log`, and `laranet-server.log` (combined with P5's `/proc/<pid>/smaps` breakdown on the same CPU in [`docs/evidence/p5-m12/README.md`](../../p5-m12/README.md)) isolate every byte:

1. **No managed leak in any host.** In all three logged .NET hosts, post-GC live heap (`heapAfterGc`) stays flat at **12.3–13.9 MiB** across 900 connections (~14–15 KiB/conn total live objects, ~10 KiB of which is Kestrel's per-connection state). Broadcast allocation is a steady **4.1 MiB/min** (~6.8 KiB/event for the HTTP trigger + ~670 B frame fan-out), completely reclaimed on every collection.
2. **The shared +12.5–13.3 MiB step at minutes 4–6 (`laranet-aot`, `laranet-r2r`, `laranet-wks`) is .NET Workstation GC's L3-sized gen0 budget.**
   - In `laranet-r2r-server.log`, `gen0` stays at `1` from `t=90s` through `t=330s` with `committed=23.0 MiB`, while `heap` grows from `13.7 → 30.1 MiB`, faulting virgin OS pages across minutes 4–6 until collection #2 (`gen=2/1/0`) fires around `t=360s`, stepping `committed` from **23.0 → 35.8 MiB (+12.8 MiB = +14.6 KiB/conn)** and dropping `heap` back to `16.6 MiB` (`heapAfterGc=13.0 MiB`).
   - Exact same step in `laranet-aot` (`43,784 → 56,600 KiB = +12.52 MiB`) and `laranet-wks` (`93,504 → 107,132 KiB = +13.31 MiB`).
   - Why this did **not** occur on the Apple M1 Pro macOS run (`laranet-aot` flat at `30.8–31.4 KiB/conn`, `1.38×` Reverb): Workstation GC sizes its gen0 budget from the CPU's **L3 cache size**. On the i9-14900HX's **36 MiB L3**, the default gen0 budget is ~24 MiB, whereas on the smaller-L3 M1 Pro gen0 collected much earlier. Once the 35.8 MiB gen0+gen1 working set is touched at minute 6, both `laranet-aot` (`49.5 → 50.3 KiB/conn`) and `laranet-r2r` (`56.5 → 57.3 KiB/conn`) plateau at `+0.2 KiB/conn/min` (collection #3 at `t=620s` reuses existing committed pages with `ws=99.0 MiB` unchanged). P5's `wks-gsz2m` run on this machine already confirmed that capping `DOTNET_GCgen0size=0x200000` eliminates that gen0 bulge (`gc` bucket drops `26.5 → 17.8 MiB`), though `run-m12-soak.sh` does not set `DOTNET_GCgen0size` by default.
3. **Demand-paged binaries + fixed first-connection runtime overhead amortized over 900 sockets.** Even at minutes 1–3 (before the minute 4–6 gen0 step), `laranet-aot` is at `34.9–35.3 KiB/conn` (`1.59–1.61×` Reverb) because Linux lazily faults ~5–6 MiB of AOT binary pages after the `idle_rss_kb` sample (`11.7 MiB`), plus ~18 MiB of one-time Kestrel/runtime startup structures amortized over 900 sockets (P5's 1,800-socket run showed the true marginal cost is ~18 KiB/conn). Reverb pays its 64.9 MiB baseline *before* the idle sample, so its delta RSS is only 21.91 KiB/conn even while its total RSS (84.2 MiB) is 50% larger than `laranet-aot` (56.0 MiB).
4. **ReadyToRun + `TieredCompilation=0` (`laranet-r2r`) eliminates the JIT drift.** `jitMethods` froze at `523` (`49 KiB` IL) from `t=90s` through `t=620s`, cutting minute-10 delta RSS by **17.7 KiB/conn** vs `laranet-wks` (`57.27` vs `75.00 KiB/conn`, `-12.3 MiB` total RSS) at a modest latency/CPU cost (P99 `2.574` vs `2.218 ms`, CPU `32.00` vs `25.97 s` — still `0.33×` Reverb's P99 and `0.95×` Reverb's CPU).
5. **Default JIT hosts (`laranet-wks` and `laranet`) keep growing.** `laranet-wks` adds continuous tiered-JIT recompilation (`jitMethods` climbs `3,428 → 3,721` across minutes 1–10) and glibc malloc arena growth on top of the gen0 step, reaching `75.00 KiB/conn` (`3.42×`). `laranet` (Server GC with DATAS) did not run a single broadcast GC until `t=570s` (`committed` jumped `16.1 → 53.3 MiB`), climbing linearly at `+4.8 KiB/conn/min` to `93.73 KiB/conn` (`4.28×`).

## 4. Verdict

**Benchmarks run; revise (Linux):**

- **Latency & delivery:** **Pass** across every configuration (`0.28–0.33×` Reverb P99, `0.29–0.34×` P50, `0.74–0.95×` CPU, 100% delivery, 0 errors/closes).
- **Memory (keep criterion: ≤ 1.5× Reverb delta RSS/conn and flat):**
  - On **macOS (M1 Pro, P4)**, `laranet-aot` met `1.5×` (`1.38×`, flat from minute 2).
  - On **Linux (i9-14900HX, 36 MiB L3)**, **every configuration exceeds `1.5×` on delta RSS/conn at minute 10** (`laranet-aot` **2.30×** — even though its **total RSS** of 56.0 MiB is **0.66×** Reverb's 84.2 MiB; `laranet-r2r` **2.61×**; `laranet-wks` **3.42×**; `laranet` **4.28×**). Both `laranet-aot` and `laranet-r2r` flatten after minute 6 (`+0.2 KiB/conn/min`), once Workstation GC finishes touching its 36 MiB L3-sized gen0 budget; `laranet-wks` drifts via tiered JIT and `laranet` (Server GC) climbs linearly without a heap hard limit.
  - Follow-up levers for a future performance pass: ship or document `DOTNET_GCgen0size` tuning (e.g. `0x200000`–`0x400000`) on high-L3 Linux CPUs for Workstation GC standalone hosts, reduce the 5.4 KiB/event HTTP trigger allocation so gen0 turns over slower, and report both total RSS and marginal per-connection RSS (e.g. 900 vs 1,800 sockets) alongside `(RSS − idle) / N`.
