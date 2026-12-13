# Valid draft reader probe

On 2026-12-13, an isolated Release console program referenced the compiled `c35bb6b` app on the HTTP benchmark machine. It used .NET 10.0.16, Server GC and disabled tiered compilation. All paths used `AppJsonContext.Default.CreateDraftRequest` and returned the same verified draft.

The 103-byte input was the following UTF-8 JSON with no trailing newline. The 4,062-byte input replaced the body text with 4,000 lowercase ASCII `x` characters.

```json
{"slug":"draft-958adb31-w3-128","title":"Draft 128","body":"Persistent draft body for M2 reader probe"}
```

For each size, warm up each path for 20,000 calls. Run three rounds in table order, reversing round two. Force a collection before each timed loop. Each loop makes 300,000 calls for the small payload or 100,000 for the large one. Measure elapsed time with `Stopwatch` and thread allocations with `GC.GetAllocatedBytesForCurrentThread()`. Each call consumes the returned body length. Setup, HTTP, pipe handling, validation and persistence are excluded.

- Stream rewinds a reusable read-only `MemoryStream` and calls `JsonSerializer.DeserializeAsync` with synchronous completion.
- Span calls `JsonSerializer.Deserialize` on the existing bytes.
- Probe + span runs `Utf8JsonReader.Read()` and `TrySkip()` with a non-final block and the serializer's reader settings before span deserialization.

| Input bytes | Path | Run 1 ns/op | Run 2 ns/op | Run 3 ns/op | Median ns/op | B/op each run |
|---:|---|---:|---:|---:|---:|---:|
| 103 | Stream | 1035.4 | 1010.4 | 1005.6 | 1010.4 | 304 |
| 103 | Span | 775.7 | 766.1 | 767.3 | 767.3 | 304 |
| 103 | Probe + span | 1107.4 | 1099.4 | 1118.3 | 1107.4 | 304 |
| 4062 | Stream | 2745.4 | 2707.0 | 2687.4 | 2707.0 | 8224 |
| 4062 | Span | 2347.8 | 2371.3 | 2356.5 | 2356.5 | 8224 |
| 4062 | Probe + span | 3359.3 | 3349.0 | 3372.9 | 3359.3 | 8224 |

Compared with the stream, the extra syntax pass plus span decode took 97.0 ns longer for the small draft and 652.3 ns longer near 4 KiB. Allocations were identical across all three paths for each size. Use the paired HTTP results to assess endpoint performance.
