# M3 Data Access Allocation Probe

On 2026-12-13, an isolated Release console program measured per-call managed allocations against PostgreSQL (`laranet_test`, isolated `PostTestSchema`) using `GC.GetTotalAllocatedBytes(precise: true)` over 3,000 post-PGO sequential calls per read case (1,000 sequential publishes for transaction cases) with full GC before each measured loop. Each call created and disposed an `AsyncServiceScope`, matching per-request scoping while excluding HTTP/Kestrel transport.

## 1. Task 1 — Published Lookup HIT (`post-001`, 200 OK)

| Variant | B/call | Delta vs Direct |
|---|---:|---:|
| Direct single `Where` -> `FirstOrDefaultAsync` | 14,289.5 | baseline |
| Direct two `Where` calls (`Where(IsPub).Where(slug)`) | 15,340.7 | +1,051.2 B |
| Chained `Apply(Published).Where(slug)` -> `FirstOrDefaultAsync` | 15,338.6 | +1,049.1 B (-2.1 B vs two `Where`s) |
| Chained + `FirstOrFailAsync` (no middleware) | 15,473.4 | +1,183.9 B (+134.8 B) |
| Single `Where` + `FirstOrFailAsync` (no middleware) | 14,427.6 | +138.1 B |
| Chained + `FirstOrFailAsync` + `ModelNotFoundMiddleware` | 15,746.0 | +1,456.5 B |
| Single `Where` + `FirstOrFailAsync` + `ModelNotFoundMiddleware` | 14,697.1 | +407.6 B |
| Chained + non-throwing `FirstOrNotFoundAsync` | 15,467.3 | +1,177.8 B |
| Single `Where` + non-throwing `FirstOrNotFoundAsync` | 14,418.3 | +128.8 B |

## 2. Task 1 — Published Lookup MISS (`draft-welcome`, 404 Not Found)

| Variant | B/call | Delta vs Direct |
|---|---:|---:|
| Direct single `Where` -> `FirstOrDefaultAsync` | 13,481.8 | baseline |
| Direct two `Where` calls (`Where(IsPub).Where(slug)`) | 14,532.7 | +1,050.9 B |
| Chained `Apply(Published).Where(slug)` -> `FirstOrDefaultAsync` | 14,532.7 | +1,050.9 B (0.0 B vs two `Where`s) |
| Chained + `FirstOrFailAsync` + inline catch | 15,716.4 | +2,234.6 B (+1,183.7 B throw/catch) |
| Single `Where` + `FirstOrFailAsync` + inline catch | 14,665.1 | +1,183.3 B |
| Chained + `FirstOrFailAsync` + `ModelNotFoundMiddleware` | 16,679.5 | +3,197.7 B (+963.1 B MW async unwind) |
| Chained + non-throwing `FirstOrNotFoundAsync` | 14,660.5 | +1,178.7 B |
| Single `Where` + non-throwing `FirstOrNotFoundAsync` | 13,611.0 | +129.2 B |

## 3. Pure `ModelNotFoundMiddleware` Overhead (in-memory, no DB)

| Variant | B/call | Delta |
|---|---:|---:|
| Direct `NextMiddleware` async HIT (no middleware) | 358.8 | baseline |
| `ModelNotFoundMiddleware` async HIT | 502.1 | +143.3 B |
| `ModelNotFoundMiddleware` async THROW/CATCH | 1,440.7 | +1,081.9 B |

## 4. Task 3 — Publish Transaction (`1,000` sequential publishes)

| Variant | B/call | Delta vs Direct |
|---|---:|---:|
| Direct `BeginTransactionAsync` + `CommitAsync` | 42,964.2 | baseline |
| `EfTransactionRunner` (capturing closure) | 43,286.1 | +321.9 B |
| State-passing `static` lambda `ExecuteAsync<TState, TResult>` | 43,469.0 | +504.9 B (+183.0 B worse than closure) |

## Attribution Summary

1. **Chaining two `.Where()` nodes** costs **+1,051 B/call** in EF Core's query pipeline (expression-tree composition, parameter extraction, and cache-key hashing). `Apply(IQueryScope<T>)` itself adds **0 B** over two direct `.Where()` calls.
2. **Exception-based 404 control flow (`FirstOrFailAsync` + `ModelNotFoundMiddleware`)** costs **+2,147 B/call** on misses (+1,184 B exception/stack-trace/faulted-task + +963 B middleware async catch) and **+278 B/call** on hits (+135 B `FirstOrFailAsync` + +143 B middleware).
3. **Non-throwing `FirstOrNotFoundAsync` with a single-predicate scope** (`PublishedBySlug(slug)`) eliminates both costs, cutting lookup overhead to **+129 B/call** in the probe (and removing the controller's own `async` state machine when returning `Task<Response>` directly).
4. **State-passing `static` lambda on `EfTransactionRunner`** allocated **+183 B more** than the regular capturing closure because EF Core's `Where(p => p.Id == state.Post.Id)` still allocates an expression closure while the generic `ValueTuple` state widens the async state machine. Keep the capturing closure overload (~+322 B/call) and remove `FirstOrFailAsync` + `ModelNotFoundMiddleware` from `Publish`.
