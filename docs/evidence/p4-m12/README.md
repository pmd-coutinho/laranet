# P4 · M12 memory per connection: Linux measurements

The decision record is [`docs/decisions/2026-12-15-m12-broadcasting.md`](../../decisions/2026-12-15-m12-broadcasting.md#2026-12-17--p4-memory-per-connection).
These are **Linux runs used to guide the work, not the keep verdict**. The keep rule compares LaraNet with Reverb on
the same machine, and that rerun is due on the Mac.

## Setup

- **Machine and toolchain:** i9-14900HX (36 MB L3), NixOS, Linux 7.3.7-zen1, .NET SDK 10.0.404, Release builds.
- **Pinning:** server on CPUs 0-3 (so Server GC has 4 heaps), soak client on 4-7. Nothing else of this worktree ran on
  0-7 during a run.
- **Load:** [`benchmarks/LaraNet.BroadcastSoak`](../../../benchmarks/LaraNet.BroadcastSoak/), with the same load as the macOS
  soak (900 sockets, 10 channels, 10 events per second) but run for **4 minutes, not 10**, sampled every 30 s. RSS
  per connection is (RSS − idle RSS) / 900.
- **Host:** the `host` mode, a JIT host. Since P4 it prints a `stats` line every 10 s with allocated bytes,
  deliveries, collections per generation, GC committed bytes and working set; `server.log` keeps those lines. Bytes
  per delivery below are (allocated bytes) / (deliveries) over the broadcast phase, so they **include the HTTP trigger**
  amortised over the 90 subscribers of each event.
- **AOT host:** the `serve` mode of [`tests/aot/LaraNet.Broadcasting.AotProof`](../../../tests/aot/LaraNet.Broadcasting.AotProof/),
  published with Native AOT. It serves the same app (`1001`/`test-key`), but it has no `stats` line.
- **Revisions:** "before" is `87d4303` (`main`). "After" is the P4 working tree.
- **Heap dumps:** `dotnet-gcdump` at 900 settled sockets (`gcdump/`). The "after" dump was taken before the last
  three changes (the routing split, the signature check and the cached encoder). Those changes take about 0.1 KB more
  per connection off the in-process figure in the decision record.

## Soak, 4 minutes

| Run | GC | Settled KB/conn | Under broadcast KB/conn (every 30 s) | B/delivery | GCs | P50 / P99 ms | Delivered |
|---|---|---:|---|---:|---:|---|---|
| [`base-svr`](linux/base-svr/) | Server (DATAS) | 39.1 | 55.2 60.9 67.1 73.0 78.9 89.3 89.3 89.3 | 203 | 4 | 0.76 / 11.0 | 216,090 / 216,090 |
| [`base-wks`](linux/base-wks/) | Workstation | 39.6 | 54.3 60.3 67.3 76.8 76.8 76.8 77.0 77.0 | 199 | 3 | 0.78 / 18.0 | 216,090 / 216,090 |
| [`final-svr`](linux/final-svr/) | Server (DATAS) | 34.7 | 46.9 49.2 51.6 53.8 56.3 58.8 61.2 63.5 | 77 | 3 | 0.64 / 20.1 | 216,090 / 216,090 |
| [`final-wks`](linux/final-wks/) | Workstation | 35.3 | 47.6 54.5 57.1 57.9 58.1 58.1 58.2 59.7 | 78 | 1 | 1.20 / 2.7 | 216,090 / 216,090 |
| [`cap-svr`](linux/cap-svr/) | Server, `GCgen0MaxBudget=0x400000` | 34.8 | 47.2 49.4 51.7 54.0 56.3 58.6 60.9 63.2 | 77 | 3 | 0.64 / 13.2 | 216,090 / 216,090 |
| [`cap-wks`](linux/cap-wks/) | Workstation, `GCgen0MaxBudget=0x400000` | 35.5 | 47.2 54.1 54.1 54.1 54.5 54.5 55.7 58.0 | 78 | 1 | 0.62 / 11.1 | 216,090 / 216,090 |
| [`gsz-svr`](linux/gsz-svr/) | Server, `GCgen0size=0x400000` | 34.3 | 45.7 48.0 50.3 52.8 54.6 54.4 54.4 54.6 | 77 | 3 | 0.69 / 5.8 | 216,090 / 216,090 |
| [`gsz-wks`](linux/gsz-wks/) | Workstation, `GCgen0size=0x400000` | 35.4 | 48.3 49.7 55.4 55.5 56.6 56.6 56.8 56.8 | 77 | 6 | 1.15 / 5.4 | 216,090 / 216,090 |
| [`nodatas-svr`](linux/nodatas-svr/) | Server, DATAS off, `GCgen0MaxBudget=0x400000` | 35.4 | 47.3 49.7 52.0 54.3 56.6 58.8 61.1 63.4 | 77 | 0 | 0.59 / 6.5 | 216,090 / 216,090 |
| [`aot-wks`](linux/aot-wks/) | Native AOT, Workstation | 24.6 | 27.6 34.8 34.8 33.6 33.6 33.6 35.5 37.8 | n/a | n/a | 0.57 / 4.2 | 216,090 / 216,090 |
| [`aot-svr`](linux/aot-svr/) | Native AOT, `DOTNET_gcServer=1` (see below) | 24.8 | 34.7 34.7 34.8 34.8 34.8 34.9 37.1 39.4 | n/a | n/a | 0.71 / 2.5 | 216,090 / 216,090 |
| [`aot-wks-gsz`](linux/aot-wks-gsz/) | Native AOT, Workstation, `GCgen0size=0x400000` | 24.5 | 27.5 34.5 34.5 34.6 34.6 34.6 36.7 39.0 | n/a | n/a | 0.52 / 2.2 | 216,090 / 216,090 |

"GCs" is `GC.CollectionCount(0)` at the end, which counts collections of every generation, including those before
the broadcast started.

## Reading

- **Allocation.** Bytes per delivery, trigger included, fell from 199–203 to 77–78 (18.3 → 6.9 KB per event).
  The fan-out on its own (no HTTP trigger) went from 113.5 to 11 B per delivery; see the allocation test.
- **Settled.** RSS per settled connection fell from 39.1–39.6 KB to 34.3–35.5 KB. The managed heap at 900 settled
  sockets went from 14.3 MB to 12.2 MB (`gcdump/`).
- **The first jump.** RSS rises by about 12 KB per connection in the first 30 s of broadcasting. In `gsz-wks`, the
  working set grew 8.6 MB in the first 10 s while the GC's committed bytes did not move and only 0.9 MB had been
  allocated. That is native memory, not the heap: the JIT compiling and re-compiling (tiering) the newly hot
  broadcast path, and thread-pool threads starting. It is a fixed cost, but the soak divides it by 900. The Native AOT
  host, which has no JIT, rises by 3 KB per connection instead of 12.
- **Native AOT.** The AOT host settles about 10 KB per connection lower (24.5–24.8 KB). It stays at about 34.6 KB for
  two minutes of broadcasting, then reaches 37–39 KB at 4 minutes. The three AOT runs are almost identical: the AOT
  host had the same thread count with `DOTNET_gcServer=1`, so these runs do not show whether that setting, or
  `GCgen0size`, took effect in the AOT runtime. Treat `aot-svr` and `aot-wks-gsz` as repeats of `aot-wks`.
- **The slope.** After the jump, RSS grows with gen0 allocation until the first collection. The gen0 budget on this
  machine is large (it is sized from the 36 MB L3), so with the default settings one collection or none runs in 4
  minutes.
- **GC settings.** `GCgen0MaxBudget` changed nothing in either mode. `GCgen0size` is honoured by Workstation GC
  (6 collections instead of 1) and caps the plateau at about 57 KB per connection here, against about 60 KB without
  it. Server GC (DATAS, the .NET 10 default) ignores both settings. With DATAS off, no collection ran at all.
