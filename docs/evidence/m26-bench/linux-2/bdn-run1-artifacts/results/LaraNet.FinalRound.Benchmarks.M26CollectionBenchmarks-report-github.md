```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                           | Mean        | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|--------------------------------- |------------:|---------:|---------:|-------:|-------:|----------:|
| Linq_Pluck                       |   265.39 ns | 2.957 ns | 1.956 ns | 0.0477 |      - |     904 B |
| Collection_Pluck                 |   139.35 ns | 0.827 ns | 0.432 ns | 0.0479 |      - |     904 B |
| Linq_KeyBy                       |   639.35 ns | 6.160 ns | 4.075 ns | 0.1659 | 0.0019 |    3128 B |
| Collection_KeyBy                 |   906.53 ns | 3.977 ns | 2.366 ns | 0.1678 | 0.0019 |    3168 B |
| Linq_GroupBy                     | 1,026.72 ns | 6.372 ns | 3.333 ns | 0.2804 | 0.0019 |    5296 B |
| Collection_GroupBy               |   913.00 ns | 6.843 ns | 4.526 ns | 0.2260 | 0.0019 |    4256 B |
| Linq_Sum                         |    36.80 ns | 0.391 ns | 0.259 ns |      - |      - |         - |
| Collection_Sum                   |    46.72 ns | 0.199 ns | 0.132 ns |      - |      - |         - |
| Linq_Filter_Map_List             |   111.64 ns | 0.434 ns | 0.259 ns | 0.0191 |      - |     360 B |
| Collection_Filter_Map_Values     |   397.62 ns | 1.908 ns | 1.262 ns | 0.1407 | 0.0005 |    2656 B |
| LazyCollection_Filter_Map_ToList |   584.74 ns | 2.857 ns | 1.890 ns | 0.0896 |      - |    1696 B |
| Linq_SortBy_Take10               |   615.49 ns | 4.364 ns | 2.886 ns | 0.1068 |      - |    2024 B |
| Collection_SortBy_Take10         | 1,601.50 ns | 6.452 ns | 4.268 ns | 0.1469 |      - |    2792 B |
| Linq_Chunk10                     |   191.28 ns | 0.660 ns | 0.437 ns | 0.0761 | 0.0002 |    1432 B |
| Collection_Chunk10               |   433.32 ns | 2.620 ns | 1.559 ns | 0.1707 | 0.0014 |    3216 B |
