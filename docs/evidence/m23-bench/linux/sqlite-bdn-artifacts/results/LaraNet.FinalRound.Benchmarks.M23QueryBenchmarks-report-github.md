```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                         | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------- |----------:|---------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| Manual_Paginate_Page1          |  84.34 μs | 2.045 μs | 1.217 μs |  1.00 |    0.02 | 3.9063 | 0.9766 |  74.77 KB |        1.00 |
| LaraNet_Paginate_Page1         |  84.93 μs | 0.784 μs | 0.410 μs |  1.01 |    0.01 | 3.9063 | 0.9766 |  76.31 KB |        1.02 |
| Manual_Paginate_Page200        | 101.58 μs | 0.668 μs | 0.442 μs |  1.20 |    0.02 | 3.9063 | 0.9766 |  76.51 KB |        1.02 |
| LaraNet_Paginate_Page200       | 103.92 μs | 1.619 μs | 0.963 μs |  1.23 |    0.02 | 3.9063 | 0.9766 |  78.05 KB |        1.04 |
| Manual_SimplePaginate_Page200  |  84.80 μs | 5.489 μs | 3.267 μs |  1.01 |    0.04 | 3.4180 | 0.4883 |   66.6 KB |        0.89 |
| LaraNet_SimplePaginate_Page200 |  82.35 μs | 2.571 μs | 1.345 μs |  0.98 |    0.02 | 3.4180 | 0.9766 |  67.28 KB |        0.90 |
| Manual_Cursor_Deep             |  69.96 μs | 1.486 μs | 0.777 μs |  0.83 |    0.01 | 3.4180 | 0.9766 |  67.58 KB |        0.90 |
| LaraNet_Cursor_Deep            |  78.27 μs | 1.322 μs | 0.691 μs |  0.93 |    0.01 | 3.9063 | 0.9766 |  74.91 KB |        1.00 |
