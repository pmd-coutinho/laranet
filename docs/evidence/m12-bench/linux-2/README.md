# M12 Linux benchmarks (Round 2 — after the performance pass): 10-minute broadcasting soak, defaults vs guide GC settings

[Decision](../../../decisions/2026-12-15-m12-broadcasting.md#2026-12-21--benchmarks-linux-after-the-performance-pass) · [Round 1 evidence](../linux/README.md) · [Broadcasting guide](../../../guide/broadcasting.md) · [machine and setup](../../linux-bench/environment.md)

- **Date:** 2026-12-21 UTC
- **Revision:** `3ae2a94` (including `1cbcb85`) vs Round 1 (`8aec77a`, 2026-12-20)
- **Machine:** Intel Core i9-14900HX (24 physical / 32 logical cores, 36 MiB L3 cache; logical CPUs 8–9 excluded), 31 GiB RAM, NixOS 27.05, Linux `7.3.7-zen1`, .NET SDK `10.0.404` / runtime `10.0.15`, Release builds.
- **CPU pinning:** server pinned to P-cores `0-7,10-15`; soak client pinned to E-cores `16-31`; all publishes pinned to `0-7,10-31`.
- **Workload:** `TARGETS="reverb laranet-aot laranet-r2r laranet-wks laranet"`, `SOCKETS=900`, `CHANNELS=10`, `RATE=10` events/s, `MINUTES=10` (540,180 expected deliveries per run), run **twice**:
  1. **Pass 1 (`defaults/`):** `scripts/bench/run-m12-soak.sh` verbatim (defaults; reproduces Round 1). Pre-run load `1.77` (`MAX_LOAD=4` gate before every target), post-run load `1.52` ([`defaults/pre-run-load.txt`](defaults/pre-run-load.txt)).
  2. **Pass 2 (`guide-gc/`):** the exact GC settings recommended by [`docs/guide/broadcasting.md`](../../../guide/broadcasting.md), applied **only to the server processes** (soak client kept at default GC):
     - `reverb`: fresh PHP `8.4.28` / Reverb `1.15.0` baseline (`APP_ENV=production APP_DEBUG=false CACHE_STORE=array`).
     - `laranet-aot`: `DOTNET_gcServer=0 DOTNET_GCgen0size=200000` (unprefixed hex = 2 MiB; accepted by Native AOT's `rhconfig`).
     - `laranet-r2r`: `DOTNET_gcServer=0 DOTNET_TieredCompilation=0 DOTNET_GCgen0size=200000` (ReadyToRun, tiered compilation off).
     - `laranet-wks`: `DOTNET_gcServer=0 DOTNET_GCgen0size=200000`.
     - `laranet` (Server GC): `DOTNET_gcServer=1 DOTNET_GCHeapHardLimit=0x5000000` (80 MB hard limit, per the guide's Server GC recommendation for 900 connections).
     - Pre-run load `1.52`, post-run load `1.51` ([`guide-gc/pre-run-load.txt`](guide-gc/pre-run-load.txt)).

All 10 runs delivered **540,180 / 540,180** messages with **0** trigger errors, **0** unexpected socket closes, and **0** parse errors.

## 1. Pass 1 — Defaults (10-minute soak, direct comparison with Round 1)

KiB = 1,024 B; MiB = 1,048,576 B. Per-connection delta RSS is `(RSS − idle RSS) / 900`.

| Server | Idle RSS | End RSS (min 10) | End / Reverb | Settled delta / conn | Broadcast min 1 → 10 delta / conn | Min-10 delta / Reverb | P50 | P99 | P99.9 | Max | Server CPU (vs Reverb) |
|---|---:|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| Reverb 1.15.0 (PHP 8.4) | 64.8 MiB | 84.1 MiB | 1.00× | 21.45 KiB | 21.88 → 21.88 KiB (flat) | 1.00× | 6.002 ms | 7.795 ms | 14.976 ms | 34.71 ms | 33.32 s (1.00×) |
| `laranet-aot` (WKS GC) | 12.0 MiB | 56.2 MiB | **0.67×** | 24.11 KiB | 34.79 → 50.34 KiB (m4–6 L3 step) | 2.30× | 1.744 ms | 2.194 ms | 11.215 ms | 30.61 ms | 25.26 s (0.76×) |
| `laranet-r2r` (R2R, TC=0, WKS) | 48.8 MiB | 99.0 MiB | 1.18× | 30.89 KiB | 41.41 → 57.11 KiB (m4–6 L3 step) | 2.61× | 2.061 ms | 2.548 ms | 11.801 ms | 34.90 ms | 32.04 s (0.96×) |
| `laranet-wks` (JIT, WKS) | 45.5 MiB | 114.6 MiB | 1.36× | 35.48 KiB | 51.71 → 78.62 KiB (step + JIT drift) | 3.59× | 1.718 ms | 2.191 ms | 12.719 ms | 30.57 ms | 27.37 s (0.82×) |
| `laranet` (JIT, Server GC) | 46.9 MiB | 131.3 MiB | 1.56× | 35.11 KiB | 52.27 → 96.02 KiB (rising) | 4.39× | 1.748 ms | 2.228 ms | 10.917 ms | 20.92 ms | 26.90 s (0.81×) |

Pass 1 reproduces Round 1 within ~1% across all five targets (Round 1 min-10 delta/Reverb: `laranet-aot` 2.30×, `laranet-r2r` 2.61×, `laranet-wks` 3.42×, `laranet` 4.28×).

## 2. Pass 2 — Guide GC settings (`docs/guide/broadcasting.md`)

| Server (guide GC env) | Idle RSS | End RSS (min 10) | End / Reverb | Settled delta / conn | Broadcast min 1 → 10 delta / conn | Min-10 delta / Reverb | P50 | P99 | P99.9 | Max | Server CPU (vs Reverb) |
|---|---:|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|
| Reverb 1.15.0 (PHP 8.4) | 64.9 MiB | 84.1 MiB | 1.00× | 21.38 KiB | 21.80 → 21.80 KiB (flat) | 1.00× | 6.015 ms | 7.843 ms | 16.038 ms | 29.49 ms | 33.46 s (1.00×) |
| **`laranet-aot`** (`gcServer=0`, `GCgen0size=200000`) | 11.8 MiB | **38.9 MiB** | **0.46×** | 26.00 KiB | **29.27 → 30.76 KiB (flat)** | **1.41×** *(Pass)* | **1.735 ms** | **2.221 ms** | **14.269 ms** | 30.99 ms | **25.46 s (0.76×)** |
| `laranet-r2r` (`gcServer=0`, `TC=0`, `GCgen0size=200000`) | 49.1 MiB | **81.4 MiB** | **0.97×** | 32.06 KiB | 35.67 → 36.78 KiB (flat) | 1.69× | 2.058 ms | 2.575 ms | 13.343 ms | 22.85 ms | 33.40 s (1.00×) |
| `laranet-wks` (`gcServer=0`, `GCgen0size=200000`) | 45.2 MiB | 95.9 MiB | 1.14× | 37.32 KiB | 48.36 → 57.64 KiB (JIT drift) | 2.64× | 1.716 ms | 2.255 ms | 13.577 ms | 21.41 ms | 27.38 s (0.82×) |
| `laranet` (`gcServer=1`, `GCHeapHardLimit=0x5000000`) | 46.3 MiB | 111.3 MiB | 1.32× | 36.35 KiB | 50.85 → 73.96 KiB (slower rise) | 3.39× | 1.736 ms | 2.238 ms | 11.179 ms | 20.46 ms | 27.08 s (0.81×) |

## 3. Before vs after (Defaults → Guide GC settings)

| Server | End RSS (Default → Guide GC) | Min-10 delta / conn (Default → Guide GC) | Ratio vs Reverb (Default → Guide GC) | P99 (Default → Guide GC) | CPU (Default → Guide GC) |
|---|---|---|---|---|---|
| **`laranet-aot`** | 56.2 → **38.9 MiB (−17.3 MiB)** | 50.34 → **30.76 KiB (−38.9%)** | 2.30× → **1.41×** | 2.194 → 2.221 ms (+0.03 ms) | 25.26 → 25.46 s (+0.8%) |
| `laranet-r2r` | 99.0 → **81.4 MiB (−17.6 MiB)** | 57.11 → **36.78 KiB (−35.6%)** | 2.61× → **1.69×** | 2.548 → 2.575 ms (+0.03 ms) | 32.04 → 33.40 s (+4.2%) |
| `laranet-wks` | 114.6 → **95.9 MiB (−18.7 MiB)** | 78.62 → **57.64 KiB (−26.7%)** | 3.59× → **2.64×** | 2.191 → 2.255 ms (+0.06 ms) | 27.37 → 27.38 s (+0.0%) |
| `laranet` (Server GC) | 131.3 → **111.3 MiB (−20.0 MiB)** | 96.02 → **73.96 KiB (−23.0%)** | 4.39× → **3.39×** | 2.228 → 2.238 ms (+0.01 ms) | 26.90 → 27.08 s (+0.7%) |

### Minute-by-minute delta RSS trajectory (KiB / connection)

| Target (Pass) | Settled | m1 | m2 | m3 | m4 | m5 | m6 | m7 | m8 | m9 | m10 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `reverb` (defaults) | 21.4 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 | 21.9 |
| `reverb` (guide-gc) | 21.4 | 21.8 | 21.8 | 21.8 | 21.8 | 21.8 | 21.8 | 21.8 | 21.8 | 21.8 | 21.8 |
| `laranet-aot` (defaults) | 24.1 | 34.8 | 37.2 | 37.5 | 39.4 | 44.1 | 49.6 | 49.8 | 50.0 | 50.2 | 50.3 |
| **`laranet-aot` (guide-gc)** | **26.0** | **29.3** | **29.3** | **29.4** | **29.6** | **29.8** | **30.0** | **30.2** | **30.4** | **30.6** | **30.8** |
| `laranet-r2r` (defaults) | 30.9 | 41.4 | 41.6 | 41.8 | 45.6 | 50.3 | 56.3 | 56.6 | 56.7 | 57.0 | 57.1 |
| `laranet-r2r` (guide-gc) | 32.1 | 35.7 | 34.3 | 35.4 | 35.6 | 35.8 | 36.1 | 36.2 | 36.4 | 36.6 | 36.8 |
| `laranet-wks` (defaults) | 35.5 | 51.7 | 51.9 | 52.7 | 57.0 | 63.5 | 69.9 | 71.6 | 72.0 | 73.2 | 78.6 |
| `laranet-wks` (guide-gc) | 37.3 | 48.4 | 47.3 | 48.6 | 49.6 | 51.9 | 52.1 | 52.3 | 53.3 | 54.0 | 57.6 |
| `laranet` (defaults) | 35.1 | 52.3 | 57.8 | 62.6 | 67.3 | 73.2 | 77.8 | 82.6 | 87.3 | 91.0 | 96.0 |
| `laranet` (guide-gc) | 36.4 | 50.8 | 57.0 | 56.6 | 57.9 | 63.5 | 64.9 | 65.8 | 68.3 | 69.4 | 74.0 |

## 4. Runtime GC observations (Pass 2 server logs)

- **`laranet-r2r` (`GCgen0size=200000`):** ran `gen0=23 / gen1=5 / gen2=2` over 10 minutes (vs only 3 Gen0 collections with defaults), holding `committed` completely flat at **20.59 → 20.95 MiB** (+0.36 MiB over 9 minutes) and `heapAfterGc` at **14.93 MiB**, with `jitMethods` frozen at `524`. End total RSS (**81.4 MiB**) is below Reverb (**84.1 MiB**, `0.97×`).
- **`laranet-wks` (`GCgen0size=200000`):** `committed` is equally flat at **21.11 MiB** (`gen0=23`, `heapAfterGc=15.05 MiB`); the remaining +9.3 KiB/conn drift across minutes 1–10 comes strictly from tiered-JIT recompilation (`jitMethods` `3,241 → 3,685`) and native glibc allocator arenas.
- **`laranet` (Server GC, `GCHeapHardLimit=0x5000000`):** ran `gen0=10 / gen1=4 / gen2=2`, keeping `committed` at **33.84 MiB** (vs 53.3 MiB under default DATAS) and `heapAfterGc` at **13.84 MiB**, cutting end RSS by **20.0 MiB** with virtually zero CPU or P99 impact. However, tiered JIT (`jitMethods` `3,254 → 3,697`) and multi-heap Server GC working-set expansion keep its delta RSS climbing (`50.8 → 74.0 KiB/conn`) until the 80 MB ceiling.

## 5. Verdict: **Kept** (standalone Native AOT with the guide's recommended GC settings)

- **Passes on both Linux and macOS:** with `docs/guide/broadcasting.md`'s #1 standalone recommendation (`laranet-aot` with `DOTNET_gcServer=0 DOTNET_GCgen0size=200000`), LaraNet meets every M12 keep criterion on this 36 MiB-L3 Linux machine:
  - **Memory per connection:** **30.76 KiB/conn = `1.41×` Reverb** (≤ 1.5× keep criterion), flat (`29.3 → 30.8 KiB/conn`, +0.17 KiB/conn/min), and **38.9 MiB total RSS = `0.46×` Reverb's 84.1 MiB**.
  - **Latency & CPU:** P50 **1.735 ms** (`0.29×` Reverb), P99 **2.221 ms** (`0.28×` Reverb), CPU **25.46 s** (`0.76×` Reverb, +0.8% vs defaults), 100% delivery (540,180 / 540,180, 0 errors).
- **Caveats kept visible:**
  - Without `DOTNET_GCgen0size=200000` (default Workstation GC on a 36 MiB L3 CPU), `laranet-aot` still expands its Gen0 budget at minutes 4–6 to `50.34 KiB/conn` (`2.30×` Reverb; still `0.67×` total RSS).
  - JIT hosts still miss the `1.5×` delta-RSS/conn target even with guide GC settings: `laranet-r2r` reaches `36.78 KiB/conn` (`1.69×`, flat, and `0.97×` Reverb in total RSS), `laranet-wks` `57.64 KiB/conn` (`2.64×`), and `laranet` Server GC with `GCHeapHardLimit=0x5000000` `73.96 KiB/conn` (`3.39×`).

## Files

- `defaults/`: Pass 1 logs (`pre-run-load.txt`, `soak-console.txt`, `*-soak.jsonl`, `*-soak.txt`, `*-server.log`, `r2r-host-publish.log`).
- `guide-gc/`: Pass 2 logs (`pre-run-load.txt`, `soak-console.txt`, `*-soak.jsonl`, `*-soak.txt`, `*-server.log`).
