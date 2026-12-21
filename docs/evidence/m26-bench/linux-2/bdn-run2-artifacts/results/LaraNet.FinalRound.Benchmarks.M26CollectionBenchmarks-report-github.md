```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                           | Mean        | Error     | StdDev   | Gen0   | Gen1   | Allocated |
|--------------------------------- |------------:|----------:|---------:|-------:|-------:|----------:|
| Linq_Pluck                       |   253.11 ns |  2.440 ns | 1.614 ns | 0.0477 |      - |     904 B |
| Collection_Pluck                 |   141.84 ns |  0.666 ns | 0.397 ns | 0.0479 |      - |     904 B |
| Linq_KeyBy                       |   664.99 ns |  4.550 ns | 2.708 ns | 0.1659 | 0.0019 |    3128 B |
| Collection_KeyBy                 |   855.53 ns |  3.800 ns | 2.513 ns | 0.1678 | 0.0019 |    3168 B |
| Linq_GroupBy                     | 1,034.88 ns | 10.948 ns | 7.242 ns | 0.2804 | 0.0019 |    5296 B |
| Collection_GroupBy               |   929.72 ns |  4.933 ns | 3.263 ns | 0.2260 | 0.0019 |    4256 B |
| Linq_Sum                         |    38.12 ns |  0.155 ns | 0.103 ns |      - |      - |         - |
| Collection_Sum                   |    46.95 ns |  0.246 ns | 0.163 ns |      - |      - |         - |
| Linq_Filter_Map_List             |   112.12 ns |  0.698 ns | 0.461 ns | 0.0191 |      - |     360 B |
| Collection_Filter_Map_Values     |   399.14 ns |  3.344 ns | 2.212 ns | 0.1407 | 0.0005 |    2656 B |
| LazyCollection_Filter_Map_ToList |   584.12 ns |  3.108 ns | 2.056 ns | 0.0896 |      - |    1696 B |
| Linq_SortBy_Take10               |   646.28 ns |  4.585 ns | 3.033 ns | 0.1068 |      - |    2024 B |
| Collection_SortBy_Take10         | 1,608.59 ns |  5.254 ns | 3.475 ns | 0.1469 |      - |    2792 B |
| Linq_Chunk10                     |   201.66 ns |  1.768 ns | 1.052 ns | 0.0761 | 0.0002 |    1432 B |
| Collection_Chunk10               |   426.07 ns |  4.503 ns | 2.978 ns | 0.1707 | 0.0014 |    3216 B |
