```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                         | Mean      | Error     | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------- |----------:|----------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| Manual_Paginate_Page1          |  80.85 μs |  0.595 μs | 0.311 μs |  1.00 |    0.01 | 3.9063 | 0.9766 |  74.81 KB |        1.00 |
| LaraNet_Paginate_Page1         |  83.34 μs |  0.816 μs | 0.427 μs |  1.03 |    0.01 | 3.9063 | 0.9766 |  76.28 KB |        1.02 |
| Manual_Paginate_Page200        |  98.98 μs |  1.095 μs | 0.724 μs |  1.22 |    0.01 | 3.9063 | 0.9766 |  76.55 KB |        1.02 |
| LaraNet_Paginate_Page200       | 101.22 μs |  0.709 μs | 0.469 μs |  1.25 |    0.01 | 3.9063 | 0.9766 |  78.02 KB |        1.04 |
| Manual_SimplePaginate_Page200  |  81.33 μs |  0.680 μs | 0.356 μs |  1.01 |    0.01 | 3.4180 | 0.4883 |  66.65 KB |        0.89 |
| LaraNet_SimplePaginate_Page200 |  81.51 μs |  0.276 μs | 0.144 μs |  1.01 |    0.00 | 3.4180 | 0.4883 |  67.26 KB |        0.90 |
| Manual_Cursor_Deep             |  72.15 μs | 12.091 μs | 7.195 μs |  0.89 |    0.08 | 3.4180 | 0.4883 |  67.63 KB |        0.90 |
| LaraNet_Cursor_Deep            |  73.06 μs |  8.394 μs | 4.390 μs |  0.90 |    0.05 | 3.4180 | 0.4883 |  69.68 KB |        0.93 |
