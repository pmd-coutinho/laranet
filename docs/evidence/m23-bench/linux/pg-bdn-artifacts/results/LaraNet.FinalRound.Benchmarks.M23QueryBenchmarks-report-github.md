```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                         | Mean     | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------- |---------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| Manual_Paginate_Page1          | 380.1 μs | 73.77 μs | 43.90 μs |  1.01 |    0.16 | 1.9531 |  62.39 KB |        1.00 |
| LaraNet_Paginate_Page1         | 385.5 μs | 69.90 μs | 41.60 μs |  1.03 |    0.15 | 1.9531 |  64.14 KB |        1.03 |
| Manual_Paginate_Page200        | 579.1 μs | 94.24 μs | 56.08 μs |  1.54 |    0.22 | 1.9531 |  64.16 KB |        1.03 |
| LaraNet_Paginate_Page200       | 595.8 μs | 80.59 μs | 53.30 μs |  1.59 |    0.22 |      - |  65.89 KB |        1.06 |
| Manual_SimplePaginate_Page200  | 286.5 μs | 31.36 μs | 20.74 μs |  0.76 |    0.10 | 2.9297 |  59.01 KB |        0.95 |
| LaraNet_SimplePaginate_Page200 | 277.6 μs | 14.26 μs |  7.46 μs |  0.74 |    0.08 | 2.9297 |  59.87 KB |        0.96 |
| Manual_Cursor_Deep             | 102.4 μs |  9.67 μs |  5.75 μs |  0.27 |    0.03 | 2.9297 |  60.28 KB |        0.97 |
| LaraNet_Cursor_Deep            | 164.9 μs | 89.76 μs | 59.37 μs |  0.44 |    0.16 | 2.9297 |  67.34 KB |        1.08 |
