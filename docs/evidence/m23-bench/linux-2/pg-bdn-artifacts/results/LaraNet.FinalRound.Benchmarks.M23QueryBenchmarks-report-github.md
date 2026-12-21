```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                         | Mean     | Error     | StdDev    | Median   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------- |---------:|----------:|----------:|---------:|------:|--------:|-------:|----------:|------------:|
| Manual_Paginate_Page1          | 503.9 μs | 307.49 μs | 203.39 μs | 397.0 μs |  1.12 |    0.56 | 1.9531 |  62.36 KB |        1.00 |
| LaraNet_Paginate_Page1         | 433.9 μs |  96.68 μs |  57.53 μs | 438.3 μs |  0.96 |    0.31 | 1.9531 |  63.96 KB |        1.03 |
| Manual_Paginate_Page200        | 601.2 μs | 110.29 μs |  65.63 μs | 583.9 μs |  1.34 |    0.42 | 1.9531 |  64.24 KB |        1.03 |
| LaraNet_Paginate_Page200       | 613.6 μs |  90.64 μs |  53.94 μs | 603.7 μs |  1.36 |    0.42 | 2.9297 |  65.81 KB |        1.06 |
| Manual_SimplePaginate_Page200  | 324.0 μs |  67.71 μs |  40.30 μs | 321.6 μs |  0.72 |    0.23 | 2.9297 |  59.01 KB |        0.95 |
| LaraNet_SimplePaginate_Page200 | 304.0 μs |  30.16 μs |  19.95 μs | 302.2 μs |  0.68 |    0.20 | 2.9297 |   59.7 KB |        0.96 |
| Manual_Cursor_Deep             | 103.0 μs |  11.11 μs |   5.81 μs | 100.4 μs |  0.23 |    0.07 | 2.9297 |  59.95 KB |        0.96 |
| LaraNet_Cursor_Deep            | 114.2 μs |  26.14 μs |  17.29 μs | 109.0 μs |  0.25 |    0.08 | 2.9297 |  62.13 KB |        1.00 |
