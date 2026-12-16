# M10 benchmark evidence: Blade views against Razor Pages

[Decision](../../decisions/2026-12-14-m10-blade-views.md#2026-12-15--benchmark-against-razor-pages) · [summary](summary.md) · [build-error locations](build-errors.md) · [dev-loop timings](dev-loop/)

Run on 2026-12-15 UTC, with every other worker idle. The question is from the [M10 keep rule](../../history/milestones-m0-m10.md#m10--blade-style-server-rendered-views). Do the publishing app's pages, rendered by LaraNet's source-generated Blade views, meet the [comparison rules](../../../ROADMAP.md#comparison-rules) against the same pages in ASP.NET Core Razor Pages? How do the build-error location and the edit-to-refresh loop compare?

## The two hosts

- **LaraNet Blade:** `src/PoC.App` (Release) with the M9 cookie session store (`--session-store cookie`). The pages are the M10 views in `Views/`.
- **Razor Pages:** [`benchmarks/RazorPages.Baseline`](../../../benchmarks/RazorPages.Baseline/) (Release). It uses precompiled Razor: the Razor SDK compiles the views at build time, and there is no runtime compilation package. It runs with Server GC, in the Production environment. It uses the same `PoC.Data` (EF Core context, pool size, Npgsql data source and SQL diagnostics), the same LINQ queries, and the same validation (`UpdatePostRequest.Validate()`).
  - Mechanisms are ASP.NET Core's own: cookie authentication for the signed-in author, antiforgery (form field `_token`), cookie TempData for flash, `UseHttpMethodOverride` for `_method`, and `UseStatusCodePagesWithReExecute` for error pages.
  - Resource-based `IAuthorizationService` implements the draft policy, in the handler and for the view's publish form, as `@can` does.
  - The layout is a `_Layout.cshtml` with `_ViewStart`. The components (`<x-field>`, `<x-textarea>`, `<x-flash>`) are partials. Links use `Url.Page` wherever the Blade views use `route()`.
  - A failed form uses post/redirect/get: the errors and values go into TempData, and the next GET puts them into `ModelState`, where the partials read them. This matches LaraNet's redirect-back contract. Re-rendering on POST is the more common Razor idiom, but it would be a different workload.
  - One change to PoC.App: the post list takes `?size=` (1–100, default 20), for the two list sizes. `BrowserContractM10Tests` covers it.

### Same HTML

Before any load, each run fetched every page on both hosts. It compared the pages after a normalization: CSRF token values replaced, whitespace between tags removed, other whitespace runs collapsed and character references decoded. They were **identical in all 12 runs**. The raw pages are in [`html/`](html/), from a validation run of the same code.

Intentional differences (byte level, or not on a measured page):

| Difference | Why |
|---|---|
| Razor pages are 155 B larger per CSRF field (1 field on most pages, 3 on the edit form) | ASP.NET Core's antiforgery request token is a 155-character protected token, generated once per request. LaraNet's `_token` is the session's 43-character token. |
| `'` is `&#x27;` in Razor and `&#39;` in LaraNet; whitespace differs slightly (blank lines) | Encoder and template whitespace. The DOM is the same. |
| LaraNet sends `Set-Cookie` for the session and `XSRF-TOKEN` on every response. Razor sends cookies only when they change: sign-in, a new antiforgery cookie, a flash written or read. | LaraNet's cookie store re-encrypts the session for its sliding idle timeout. This is real per-request work, and it is counted. |
| Razor sends `Cache-Control: no-cache, no-store`, `Pragma` and `X-Frame-Options` on pages with a token | ASP.NET Core antiforgery defaults. |
| Razor responses are chunked; LaraNet's carry `Content-Length` | Framework behavior. |
| A missing draft runs the pipeline twice on Razor (status code re-execute) | The documented ASP.NET Core way to render error pages. |
| An anonymous edit redirects to `/login?ReturnUrl=…` on Razor and to `/login` on LaraNet (intended URL in the session) | Cookie authentication's convention. The runner accepts either. |
| An unrouted URL gets a plain-text 404 from LaraNet (outside the web group) and an HTML 404 from Razor | Not a measured page. |
| The Razor baseline has no create-draft page and no upload handler (the upload page renders, for the home page's link) | Not measured. |

## Workloads

Each workload is a GET by Ada (author 1), signed in. The cookies are taken once per scenario and replayed by all 32 workers, so every request does the same work. On both hosts the cookies are stateless, so this is valid. Every response is checked for its status and its exact length. Pages were checked for content first: row count, flash, error and old input, and escaping.

| # | Workload | Request | SQL |
|---|---|---|---|
| 1 | Post list, 10 posts | `GET /posts?size=10` | 2 |
| 2 | Post list, 100 posts | `GET /posts?size=100` | 2 |
| 3 | Encoding-heavy list | `GET /posts?size=100` over 100 newer posts whose titles have 16 characters to escape each (`<b>Q&A #001</b>: "Tom" & 'Jerry' <script>…`) | 2 |
| 4 | Edit form | `GET /posts/draft-welcome/edit` | 1 |
| 5 | Edit form with errors and old input | The same GET, replaying the cookies a failed PUT (empty title) left: the error under the title and the old body, escaped | 1 |
| 6 | Home page | `GET /` | 0 |
| 7 | Error page | `GET /posts/no-such-draft/edit`: 404 HTML error page | 1 |
| 8 | Form cycle | The M9 cycle: GET the edit form, PUT through POST + `_method` with the CSRF token, follow the redirect and render `Draft saved.` One worker = one signed-in browser with its own draft. | 4 per cycle |

SQL per request is enforced as exactly these counts on both hosts; it was exact in every run.

## Machine and protocol

- Intel Core i9-14900HX (32 logical CPUs), NixOS, Linux 7.3.7-zen1, .NET SDK 10.0.404, Release, Server GC. Runner and hosts share the machine.
- PostgreSQL 17 in the existing `laranet-pg` container, not modified. Every run creates a fresh schema per host, migrates and seeds it, and reseeds before each scenario.
- 32 workers, pool 32; 5 s warmup and 10 s measurement per scenario and host.
- 12 runs, interleaved: odd runs start with LaraNet, even runs (`-rev`) with Razor Pages. Each log starts with the UTC time, the revision, a hash of the code diff, and the 1/5/15-minute load average. [`scripts/run-m10-bench.sh`](../../../scripts/bench/run-m10-bench.sh) waits until the 1-minute load is at most 2 before every run; the starts ranged 1.56–1.96.
- No builds or tests ran during the 12 runs. Every run is kept, and none failed.
- Code: `4017e7a` plus this commit's changes, uncommitted at run time. The `code 3cb99f69e768` hash in each log is `git diff HEAD -- src benchmarks ':!*.md'` with the new files added as intent-to-add. It is the same for all 12 runs and for the committed code, apart from `benchmarks/summarize_m10_bench.py`, which was written during the runs.

## Order effect

Whichever host runs first in a run is faster on the mid-sequence workloads: 10–20% on workloads 3, 4, 5 and 7. It makes no difference on 1, 2 and 6, whichever host it is. This matches the CPU cooling to a load of 2 before each run, then heating through the first host's two minutes. Because the order alternates, the median of the paired ratios still compares like with like. [summary.md](summary.md) also gives **position-matched** ratios: each host when first against the other when first, and the same for second. Those agree with the medians.

## Measurement artifact

As in M9, the GC snapshot sometimes goes backwards in a window with a Gen2 collection, so the runner clamps B/request to 0 or reports a few kB. The summary leaves those pairs out of the B/request columns only, and lists them. Allocation within the kept pairs varies by under 1%.

## Developer loop and build errors

- [`dev-loop-timing.py`](dev-loop-timing.py) applies the [M10 dev-loop protocol](../m10-blade/dev-loop.md) to both engines, on scratch copies, under `dotnet watch` (Debug, no database, `DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1`). Each engine got the same home page model and edits. It ran twice per engine, alternating, after the load runs: [`dev-loop/`](dev-loop/). An earlier Blade run started while the machine was still loaded, and is not used.
- [`build-errors.py`](build-errors.py) makes three mistakes in each engine: a misspelt model member, component or partial name, and route or page name. It builds each one, and runs the app when the build passes. The output is in [build-errors.md](build-errors.md). The Razor partial mistake builds; at run time the page fails with `InvalidOperationException: The partial view '_Feild' was not found`, so the browser gets a 500. The misspelt page name builds, and `Url.Page` returns null, so the link renders as `<a>` without an `href`.

## Reproduce

```bash
dotnet build LaraNet.PoC.sln -c Release
scripts/run-m10-bench.sh            # 12 runs into docs/evidence/m10-bench (refuses to overwrite a run)
python3 benchmarks/summarize_m10_bench.py docs/evidence/m10-bench > docs/evidence/m10-bench/summary.md
# One validation pass that saves the pages of both hosts:
dotnet benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll src/PoC.App/bin/Release/net10.0/PoC.App.dll \
  benchmarks/RazorPages.Baseline/bin/Release/net10.0/RazorPages.Baseline.dll 32 --suite pages --db-max-pool-size 32 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_test" --validate-only --html-dir /tmp/pages
# Dev loop and build errors, each on a scratch copy of LaraNet.PoC (they edit files):
python3 docs/evidence/m10-bench/dev-loop-timing.py /path/to/copy/LaraNet.PoC razor   # or blade
python3 docs/evidence/m10-bench/build-errors.py /path/to/copy/LaraNet.PoC
```
