# M12 benchmark evidence (macOS): 10-minute soak against Reverb, and a heap dump

[Decision](../../../decisions/2026-12-15-m12-broadcasting.md#2026-12-16--benchmarks-macos) · [Linux partial run](../README.md) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC, on `8ce899e` (`main` with the Linux partial run) and the macOS changes to the soak scripts
in the same commit as this folder.

**These numbers come from an Apple M1 Pro** (8 performance + 2 efficiency cores, 16 GB, macOS 27.2.1, .NET SDK
10.0.405, runtime 10.0.16, Release), with native Homebrew services. They are not comparable in absolute terms with
the Linux results; only the LaraNet/Reverb ratios measured here are. macOS cannot pin threads to cores, so the server
and the soak client ran unpinned, as the only busy processes (load average 4.00 when the first target started, 2.33
for the last; see [`pre-run.txt`](pre-run.txt) and each log's header).

## Protocol

[`scripts/bench/run-m12-soak.sh`](../../../../scripts/bench/run-m12-soak.sh) with
`TARGETS="laranet reverb laranet-wks" SOCKETS=900 CHANNELS=10 RATE=10 MINUTES=10 MAX_LOAD=4`, under
`caffeinate -dimsu`, on AC power:
- **LaraNet:** the standalone `BroadcastServerHost` (`benchmarks/LaraNet.BroadcastSoak host`), app 1001.
  `laranet` uses Server GC (as PoC.App runs) and `laranet-wks` uses workstation GC. `dotnet-counters` sampled
  `System.Runtime` every 10 s.
- **Reverb:** Laravel Reverb 1.15.0 (`conformance/laravel-reverb`, `php artisan reverb:start`, production settings,
  the array cache), on Homebrew PHP 8.6.0 **with the `ev` extension**, so ReactPHP ran `ExtEvLoop`. The Linux smoke
  runs used PHP 8.4 on the `stream_select` loop.
- **Client:** 900 sockets over 10 channels, 10 events per second through the signed HTTP API, for 10 minutes. It
  records latency from just before the trigger to each socket's receipt, and the server's RSS (`ps -o rss`; macOS has
  no `/proc`).
- 10 minutes instead of 30, as the batch chose ("keep it lean"). The `laranet-wks` target was cut at **7 of 10
  minutes**, when the shell running the script reached its time limit. Its samples up to minute 7 are complete.

## Results

| Server | Idle RSS | RSS per connection, settled | During broadcasting (min 1 → last) | Delivered | P50 | P90 | P99 | P99.9 | Server CPU |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| LaraNet, Server GC | 61 MB | 33.7 KB | 55.8 → 112.2 KB, still rising | 540,630 / 540,630 | 5.74 ms | 9.89 ms | 15.60 ms | 28.60 ms | 32.9 s |
| LaraNet, workstation GC (7 min) | 58 MB | 37.3 KB | 55.7 → 55.8 KB, flat | 378,450 / 378,450 | 5.7 ms¹ | — | 15.3 ms¹ | — | — |
| Reverb 1.15.0 (`ExtEvLoop`) | 54 MB | 22.5 KB | 22.9 → 22.9 KB, flat | 540,450 / 540,450 | 13.09 ms | 17.98 ms | 26.77 ms | 33.91 ms | 50.3 s |

¹ Median of the per-minute P50 and P99 values, because the run was cut before its final summary.

No socket closed and no trigger failed. Ratios LaraNet/Reverb:
- **Latency:** P50 0.44×, P99 0.58× (Server GC). Within the 1.5× target, and better than Reverb.
- **Memory, settled:** 1.50× (Server GC), 1.66× (workstation GC).
- **Memory, under broadcast:** 2.44× with workstation GC (flat); with Server GC 4.9× after 10 minutes and still rising.
- **CPU:** LaraNet used 0.66× Reverb's CPU time for the same deliveries.

## Where LaraNet's memory goes

GC counters ([`laranet-counters.csv`](laranet-counters.csv), [`laranet-wks-counters.csv`](laranet-wks-counters.csv)):

| Run | Allocated | Gen0 / Gen1 / Gen2 collections | GC pause total | Heap after last GC | GC committed |
|---|---:|---|---:|---:|---:|
| Server GC, 10 min | 102 MB | 1 / 0 / 0 | 0.03 s | 18.2 MB | 79.9 MB |
| Workstation GC, 7 min | 77 MB | 12 / 1 / 1 | 0.23 s | 19.0 MB | 31.4 MB |

A heap dump ([`gcdump/`](gcdump/), a fresh Server GC host, the same load for 3 minutes, `dotnet-gcdump` at 900
settled sockets and again after 3 minutes of broadcasting):
- **Live managed heap:** 17.8 MB settled, and 18.2 MB after 3 minutes. Retained objects stay flat, at about 20 KB per
  connection including the process's own baseline. The biggest per-connection objects are Kestrel's
  (`Http1Connection` and its pipes, `SocketAsyncContext`, 1,027 pinned `byte[]` buffers) and LaraNet's
  `ServerConnection` and `ChannelSubscription` entries.
- **So the growth under Server GC is not a leak.** It is gen0 allocation that was never collected: about 102 MB in 10
  minutes, 17 KB per event (189 B per delivery). Ten Server GC heaps have a gen0 budget large enough that one
  collection ran in 10 minutes. Workstation GC collects often and stays flat.
- **Likely causes of the miss** (not investigated further, per the batch's rules):
  1. RSS under load is mostly the GC's committed gen0 budget, driven by about 189 B allocated per delivery (the
     frame encoding and the send queue entries), not by live objects.
  2. The settled cost (about 34–37 KB per connection against Reverb's 22.5 KB) is Kestrel's per-connection state
     and its pinned 4 KB buffers, plus the runtime's baseline committed memory. Reverb's PHP connection is a stream
     and an array.
  3. Possible fixes, for a separate task: allocate less per delivery, `GCHeapAffinitizeMask`/`GCHeapCount` or
     `DOTNET_GCgen0size` for a broadcasting process, or `DOTNET_GCConserveMemory`.

## Not run here

- The M12 JSON API A/B's third run (Linux made 2): it did not fit the 45-minute budget after the soaks and the dump.
- A 30-minute soak.

## Files

- `laranet-*`, `laranet-wks-*`, `reverb-*`: the client's JSONL and text output, the server logs, the GC counters.
- `run-m12-soak-console.log`: the script's console.
- `gcdump/`: the dump run's client output and the `dotnet-gcdump report` of each dump (the `.gcdump` files, 3 MB
  each, were not committed).
