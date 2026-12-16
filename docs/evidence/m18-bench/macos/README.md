# M18 benchmark evidence (macOS): rendering a mailable and queueing it on the request path

[Decision](../../../decisions/2026-12-15-m18-mail.md#2026-12-16--benchmarks-macos) · [machine and setup](../../backlog-macos/environment.md)

Run on 2026-12-16 UTC on `178cb92` (`main` after the M17 macOS run).

**These numbers come from an Apple M1 Pro** (8P+2E cores, 16 GB, macOS 27.2.1, .NET SDK 10.0.405, runtime 10.0.16,
Release, workstation GC), with native Homebrew PostgreSQL 17.12 and Redis 8.12.2 on loopback. They are not comparable
in absolute terms with the Linux results for M9–M11; only ratios measured here are. macOS cannot pin threads: the
benchmark ran unpinned, as the only busy process besides PostgreSQL and Redis. `LC_ALL=en_US.UTF-8`. 1-minute load at
start 3.92 ([`pre-run.txt`](pre-run.txt)), on AC power.

## Setup

[`benchmarks/LaraNet.Mail.Benchmarks`](../../../../benchmarks/LaraNet.Mail.Benchmarks/) `--filter '*'`
(BenchmarkDotNet, 3 warmup, 10 iterations, `[MemoryDiagnoser]`; [`bdn-mail-console.txt`](bdn-mail-console.txt),
[`bdn/results/`](bdn/results/)). The mailable is the M18 AOT proof's: a Markdown view with Laravel's components
(header, button, table, footer) over a three-item order, and a small attachment.

- **RenderHtml:** `Mailable.Render`. The Blade view, then Markdown (Markdig with league's renderers), the HTML layout,
  and CSS inlining of the default theme (the `CssToInlineStyles` port over a libxml-compatible parse).
- **SendToArrayMailer:** the whole send to the `array` transport: HTML and text renders, envelope, the MIME message.
- **QueueOnDatabase / QueueOnRedis:** `Mail.To(...).QueueAsync(...)` for an `IShouldQueue` mailable: the generated
  payload is stored (one `INSERT` into PostgreSQL, or one Redis push) and the mail renders later, in the worker. This is
  what runs on the request path.

## Results

| Benchmark | Mean | Allocated | vs render |
|---|---:|---:|---:|
| Render the mailable (HTML) | 306.1 µs | 694.1 KB | 1.00× |
| Send to the array mailer (render HTML and text, build MIME) | 448.8 µs | 1,241.9 KB | 1.47× |
| Queue on `database` (PostgreSQL) | 180.9 µs | 12.8 KB | 0.59× |
| Queue on `redis` | 90.7 µs | 18.4 KB | 0.30× |

For reference, the M16 run on this machine measured a plain job dispatch at 164.4 µs / 6.1 KB (`database`) and
87.1 µs / 9.4 KB (`redis`) ([M16](../../m16-bench/macos/README.md)). Queueing a mailable costs 1.10× and 1.04× that
time, and 6–9 KB more for the serialized mailable.

## Reading

- **On the request path, queue the mail.** Queueing costs about what any job dispatch costs: 0.18 ms on PostgreSQL and
  0.09 ms on Redis, with 13–18 KB allocated. Rendering moves to the worker.
- **Rendering is the expensive part:** 0.31 ms and 694 KB for one small mail, and a synchronous send 0.45 ms and
  1.2 MB. Not profiled. Likely cause: the CSS inliner reparses the theme's stylesheet (4.7 KB of rules) and parses the
  whole HTML document into a tree on every render, then matches every rule's selector against it, as
  `CssToInlineStyles` does. Nothing is cached between renders (`src/LaraNet.Mail/Rendering/CssInliner.cs` has no
  static cache). Caching the parsed rules per theme would remove part of it. It does not affect the keep rule, which is
  about output parity and delivery.
