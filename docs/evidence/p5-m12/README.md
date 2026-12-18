# P5 · M12 broadcasting: the JIT hosts' memory, Linux measurements

The decision record is [`docs/decisions/2026-12-15-m12-broadcasting.md`](../../decisions/2026-12-15-m12-broadcasting.md#2026-12-18--p5-the-jit-hosts-memory).
These are **Linux runs used to guide the work, not the keep verdict**. The keep rule compares LaraNet with Reverb on
the same machine, and that rerun is due on the Mac.

## Setup

- **Machine:** i9-14900HX, NixOS, Linux 7.3.7-zen1, .NET runtime 10.0.15, Release builds. The CPU governor is
  `powersave`, so CPU seconds moved with the clock between runs: compare CPU only between runs next to each other.
- **Load:** [`benchmarks/LaraNet.BroadcastSoak`](../../../benchmarks/LaraNet.BroadcastSoak/), the macOS round's load
  (900 sockets, 10 channels, 10 events per second), for **4 minutes**, sampled every 30 s. The server ran on CPUs 0-3
  and the client on 4-7, one run at a time. KB per connection is (RSS − idle RSS) / sockets, KB = 1,024 B.
- **RSS split:** `/proc/<pid>/smaps` every 10 s (`rss-buckets.txt` in each run, MB), with the mappings grouped as:
  - **gc**: the GC's reserved range;
  - **malloc**: the C allocator (`[heap]` and glibc's 64 MB arenas);
  - **code+loader**: `/memfd:doublemapper`, the JIT's code heap and the executable loader heaps;
  - **other anon**: everything else that is anonymous (thread stacks, other loader heaps);
  - **dll / native / other file**: pages of managed images, native libraries and other files (the Native AOT binary).

  With `GCHeapHardLimit` the GC reserves its range differently, and the split mistakes it for the C allocator. The
  `svr-hard*` runs give only totals.
- **Host:** the soak host's `host` mode (JIT), or the `serve` mode of the M12 AOT proof published with Native AOT
  (`n-aot-wks`, no `stats` line). The `stats` line now also prints the heap after the last GC, fragmentation, the
  JIT's compiled methods, IL bytes and time, and the thread counts. Reading the process's thread count allocates about
  17 KB per line (0.2–0.4 KB per event in `alloc`); after these runs it was put behind `STATS_THREADS=1`.
- **ReadyToRun:** `dotnet publish benchmarks/LaraNet.BroadcastSoak -c Release -r linux-x64 --self-contained false
  -p:PublishReadyToRun=true` (the host and `LaraNet.Core` precompiled; the shared framework already is).
- **The client's settings.** Each run's `DOTNET_*` settings also reached the soak client, except in `n-svr-hard32`
  (a first try of it failed because the client ran out of memory under the 32 MB limit). The client runs on its own
  CPUs and only the server's RSS is measured, so the memory figures stand. The latencies of those runs come from a
  client under the same settings, and Linux latencies are indicative only. The harness
  (`scripts/bench/run-m12-soak.sh`) sets them for the server only.
- **Revisions:** runs without a prefix are the P4 code (`66a6152`); `n-` runs are the P5 working tree (the send-timeout
  change). The change does not alter the GC's or the JIT's behaviour, so the settings runs on the P4 code still apply.

## Soak, 4 minutes

Columns: settled KB per connection; KB per connection under broadcast at 0.5, 1, 2, 3 and 4 minutes; growth from
the idle sample to the end of the run, in MB, in all and per bucket (images = dll + native + other file); collections
by the end (gen0/gen1/gen2, counted from the start; n/a for the AOT host); server CPU seconds over the broadcast;
P50 / P99 ms; events delivered of expected.

| Run | Settled | 0.5 | 1 | 2 | 3 | 4 | Growth | gc | malloc | code | images | GCs | CPU s | P50 / P99 | Delivered |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---:|---|---|
| [`base-wks`](linux/base-wks/) | 38.2 | 48.2 | 53.5 | 53.9 | 55.6 | 60.6 | 54.2 | 26.5 | 10.3 | 5.2 | 11.7 | 1/0/0 | 6.85 | 1.10 / 3.87 | 216090/216090 |
| [`wks-nopgo`](linux/wks-nopgo/) | 37.4 | 44.9 | 50.4 | 50.4 | 50.8 | 55.6 | 49.8 | 26.5 | 7.5 | 3.9 | 11.7 | 1/0/0 | 3.32 | 0.65 / 5.83 | 216090/216090 |
| [`wks-r2r`](linux/wks-r2r/) | 37.5 | 46.1 | 51.5 | 51.6 | 51.8 | 56.2 | 50.4 | 26.2 | 6.2 | 5.1 | 12.5 | 1/0/0 | 4.46 | 0.62 / 3.97 | 216090/216090 |
| [`wks-r2r-nopgo`](linux/wks-r2r-nopgo/) | 41.1 | 45.3 | 52.2 | 52.5 | 52.9 | 57.7 | 51.6 | 26.5 | 7.7 | 4.1 | 13.1 | 1/0/0 | 3.82 | 0.71 / 16.60 | 216090/216090 |
| [`wks-tc0`](linux/wks-tc0/) | 32.0 | 41.1 | 46.3 | 46.3 | 46.4 | 51.1 | 45.6 | 26.5 | 6.2 | 2.0 | 10.6 | 1/0/0 | 8.34 | 1.97 / 5.87 | 216090/216090 |
| [`wks-r2r-tc0`](linux/wks-r2r-tc0/) | 31.8 | 36.0 | 41.1 | 41.1 | 41.2 | 45.9 | 41.0 | 26.5 | 1.2 | 1.8 | 11.1 | 1/0/0 | 4.47 | 0.91 / 5.38 | 216090/216090 |
| [`wks-gsz2m`](linux/wks-gsz2m/) | 40.4 | 50.3 | 50.8 | 50.0 | 51.9 | 51.9 | 46.9 | 17.8 | 11.7 | 5.4 | 11.8 | 11/4/2 | 3.66 | 0.64 / 10.10 | 216090/216090 |
| [`wks-1800`](linux/wks-1800/) | 28.1 | 33.6 | 34.8 | 37.3 | 39.9 | 42.3 | 75.3 | 48.4 | 9.4 | 5.4 | 11.7 | 2/1/0 | 13.80 | 2.02 / 4.14 | 432360/432360 |
| [`svr`](linux/svr/) | 37.9 | 46.9 | 50.6 | 55.9 | 60.8 | 65.5 | 58.4 | 30.4 | 9.9 | 5.3 | 11.9 | 3/1/0 | 5.83 | 0.76 / 5.39 | 216090/216090 |
| [`svr-conserve`](linux/svr-conserve/) | 37.7 | 47.6 | 50.1 | 55.5 | 60.3 | 65.3 | 58.3 | 30.6 | 9.8 | 5.3 | 11.7 | 3/1/0 | 9.44 | 1.55 / 2.64 | 216090/216090 |
| [`svr-nodatas-gsz`](linux/svr-nodatas-gsz/) | 38.2 | 60.7 | 60.6 | 61.1 | 62.1 | 64.1 | 57.3 | 28.8 | 10.0 | 5.3 | 11.7 | 1/0/0 | 8.30 | 1.41 / 2.47 | 216090/216090 |
| [`svr-nodatas-h1`](linux/svr-nodatas-h1/) | 38.6 | 48.5 | 50.8 | 59.0 | 60.0 | 60.3 | 54.4 | 27.0 | 9.7 | 5.4 | 11.7 | 1/0/0 | 9.18 | 1.52 / 2.64 | 216090/216090 |
| [`svr-hard80`](linux/svr-hard80/) | 37.2 | 47.6 | 50.0 | 54.2 | 54.4 | 54.6 | 49.2 | n/a | n/a | n/a | n/a | 5/1/0 | 5.06 | 0.74 / 2.87 | 216090/216090 |
| [`n-aot-wks`](linux/n-aot-wks/) | 23.7 | 26.7 | 34.2 | 34.3 | 34.4 | 38.1 | 33.2 | 25.2 | 0.5 | 0.0 | 5.1 | n/a | 7.71 | 1.53 / 2.63 | 216090/216090 |
| [`n-wks`](linux/n-wks/) | 36.4 | 46.8 | 52.4 | 53.0 | 53.9 | 58.2 | 52.1 | 26.0 | 8.9 | 5.3 | 11.6 | 1/0/0 | 9.05 | 1.52 / 2.77 | 216090/216090 |
| [`n-wks2`](linux/n-wks2/) | 36.3 | 46.8 | 52.2 | 52.3 | 52.5 | 57.1 | 51.3 | 26.1 | 7.9 | 5.4 | 11.7 | 1/0/0 | 9.02 | 1.49 / 2.67 | 216090/216090 |
| [`n-r2r-nopgo-wks`](linux/n-r2r-nopgo-wks/) | 37.5 | 45.8 | 51.6 | 51.9 | 52.4 | 57.1 | 51.2 | 26.3 | 8.4 | 3.7 | 12.5 | 1/0/0 | 8.88 | 1.68 / 2.76 | 216090/216090 |
| [`n-r2r-qj0-nopgo-wks`](linux/n-r2r-qj0-nopgo-wks/) | 34.9 | 41.0 | 48.2 | 48.4 | 48.6 | 53.3 | 47.8 | 26.2 | 5.5 | 3.5 | 12.3 | 1/0/0 | 8.96 | 1.66 / 2.72 | 216090/216090 |
| [`n-tc0-wks`](linux/n-tc0-wks/) | 31.6 | 40.3 | 45.2 | 45.3 | 45.3 | 49.5 | 44.2 | 26.2 | 5.1 | 2.0 | 10.8 | 1/0/0 | 10.04 | 2.19 / 3.08 | 216090/216090 |
| [`n-r2r-tc0-wks`](linux/n-r2r-tc0-wks/) | 31.0 | 34.9 | 40.7 | 40.8 | 40.8 | 44.9 | 40.3 | 26.1 | 1.2 | 1.8 | 11.0 | 1/0/0 | 10.27 | 2.23 / 3.21 | 216090/216090 |
| [`n-r2r-tc0-wks2`](linux/n-r2r-tc0-wks2/) | 31.1 | 35.4 | 41.1 | 41.2 | 41.3 | 45.5 | 40.7 | 26.0 | 1.5 | 1.8 | 11.0 | 1/0/0 | 10.12 | 2.24 / 3.15 | 216090/216090 |
| [`n-svr-nodatas-h1-gsz`](linux/n-svr-nodatas-h1-gsz/) | 36.1 | 46.5 | 48.2 | 53.5 | 59.0 | 64.4 | 57.6 | 31.1 | 8.8 | 5.3 | 11.6 | 1/0/0 | 9.04 | 1.57 / 2.70 | 216090/216090 |
| [`n-svr-hard32`](linux/n-svr-hard32/) | 36.6 | 47.2 | 48.6 | 49.3 | 48.2 | 51.4 | 46.6 | n/a | n/a | n/a | n/a | 11/4/2 | 9.46 | 1.49 / 2.77 | 216090/216090 |

The runs:

| Run | GC | Runtime settings | Code |
|---|---|---|---|
| `base-wks` | Workstation | defaults | P4 |
| `wks-nopgo` | Workstation | `TieredPGO=0` | P4 |
| `wks-r2r` | Workstation | ReadyToRun | P4 |
| `wks-r2r-nopgo` | Workstation | ReadyToRun, `TieredPGO=0` | P4 |
| `wks-tc0` | Workstation | `TieredCompilation=0` | P4 |
| `wks-r2r-tc0` | Workstation | ReadyToRun, `TieredCompilation=0` | P4 |
| `wks-gsz2m` | Workstation | `GCgen0size=0x200000` (a collection every 30 s: the retention check) | P4 |
| `wks-1800` | Workstation | defaults, **1,800 sockets** (KB per connection divided by 1,800) | P4 |
| `svr` | Server (DATAS) | defaults | P4 |
| `svr-conserve` | Server (DATAS) | `GCConserveMemory=7` | P4 |
| `svr-nodatas-gsz` | Server, 4 heaps | `GCDynamicAdaptationMode=0`, `GCgen0size=0x400000` | P4 |
| `svr-nodatas-h1` | Server, 1 heap | `GCDynamicAdaptationMode=0`, `GCHeapCount=1` | P4 |
| `svr-hard80` | Server (DATAS) | `GCHeapHardLimit=0x5000000` (80 MB) | P4 |
| `n-aot-wks` | Workstation | Native AOT | P5 |
| `n-wks`, `n-wks2` | Workstation | defaults | P5 |
| `n-r2r-nopgo-wks` | Workstation | ReadyToRun, `TieredPGO=0` | P5 |
| `n-r2r-qj0-nopgo-wks` | Workstation | ReadyToRun, `TC_QuickJit=0`, `TieredPGO=0` | P5 |
| `n-tc0-wks` | Workstation | `TieredCompilation=0` | P5 |
| `n-r2r-tc0-wks`, `n-r2r-tc0-wks2` | Workstation | ReadyToRun, `TieredCompilation=0` | P5 |
| `n-svr-nodatas-h1-gsz` | Server, 1 heap | `GCDynamicAdaptationMode=0`, `GCHeapCount=1`, `GCgen0size=0x400000` | P5 |
| `n-svr-hard32` | Server (DATAS) | `GCHeapHardLimit=0x2000000` (32 MB) | P5 |

## Reading

- **A fixed cost.** At 1,800 sockets (`wks-1800`) the settled figure is 28.1 KB per connection, against 38.2 KB at
  900 (`base-wks`). The idle RSS is the same (45.8 MB), so a settled connection costs 18.0 KB at the margin, and
  about 18 MB is paid once when the first connections arrive. The soak divides that by the number of sockets.
- **The JIT's share.** From idle to the end, `base-wks` grew 54.2 MB. The C allocator gave 10.3 MB of that and the
  code heap 5.2 MB. Image pages touched for the first time gave 11.7 MB, and the GC's range 26.5 MB. The Native AOT
  host (`n-aot-wks`) grew 33.2 MB: 25.2 MB of GC range, 6.7 MB of image pages, almost nothing else.
- **The slow rise is the JIT's.**
  - In `base-wks` the C allocator kept growing in minutes 2–4 (10.4 → 12.4 MB) as methods reached their
    recompilation threshold. With tiered compilation off it stays at 1.2–1.5 MB.
  - With a collection every 30 s (`wks-gsz2m`), the heap after each collection stayed at 13.7 MB from minute 2 to
    the end. Nothing is retained per delivery or per minute.
- **Every host's step at minute 4** (about +4 KB per connection, the Native AOT host included) is the GC's gen0 running
  into pages it had not touched before. On this machine gen0's budget is sized from the 36 MB L3, so the first
  Workstation collection comes late.
- **Runtime settings.** ReadyToRun with tiered compilation off (`n-r2r-tc0-wks`, `-wks2`) grew 40.3–40.7 MB, against
  51.3–52.1 MB for the defaults (`n-wks`, `-wks2`): 10.6–11.8 MB less (11–13 KB per connection at 4 minutes), with the C allocator at 1.2–1.5 MB and the code heap
  at 1.8 MB. Everything else saves 1–8 MB:
  - tiered compilation off alone, 8 MB;
  - ReadyToRun with QuickJit and `TieredPGO` off, 4 MB;
  - ReadyToRun or `TieredPGO` off, or both, within the 2–3 MB noise between runs.
- **CPU** (the soak's `cpu_pct` per 30 s sample, steady minutes, runs next to each other):
  - JIT with the defaults: 3.1–3.8% of a core;
  - ReadyToRun with tiered compilation off: 3.9–4.5%, about 25% more;
  - Native AOT: 3.1–3.4%.

  The earlier pair on the P4 code (`base-wks` 2.4–3.7%, `wks-r2r-tc0` 1.2–1.7% after the first minute) shows the
  opposite: the clock moved between those runs. The CPU cost is expected, but its size is for the Mac round.
- **Server GC** collected nothing during the broadcast under the defaults, DATAS off, one heap, `GCgen0size` or
  `GCConserveMemory`. It rose at the allocation rate, about 2.4 KB per connection every 30 s. Only a heap hard limit
  made it collect: `svr-hard80` levelled off at 54.2–54.6 KB from minute 2, after two collections.
- **Allocation.** With the trigger included, the soak allocates about 7 KB per event, or 4.2 MB a minute (0.2–0.4 KB
  of it the stats line's thread count). The HTTP
  trigger is 5.4 KB of each event, and the fan-out about 670 B (the frame).

## The JIT's compilations

`DOTNET_JitStdOutFile` with `DOTNET_JitDisasmSummary=1`, P4 code, Workstation GC, 900 sockets, 90 s of broadcast
([`jit/summary.md`](jit/summary.md)). "Generic over LaraNet types" means framework generics instantiated over a
LaraNet type.

## Heap at 900 settled sockets

[`gcdump/settled-900-top-types.txt`](gcdump/settled-900-top-types.txt): 12.1 MB, 13.4 KB per connection, about
10 KB of it Kestrel's. Before P5, each connection also kept these, all gone now:
- the writer loop's linked `CancellationTokenSource`, with its registration on the connection's token
  (`CallbackNode`, `Registrations`) and a `TimerQueueTimer`;
- `Task.Run`'s `UnwrapPromise` and the task around the writer loop.
