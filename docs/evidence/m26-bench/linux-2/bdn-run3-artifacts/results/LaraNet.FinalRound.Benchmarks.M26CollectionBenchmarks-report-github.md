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
| Linq_Pluck                       |   251.77 ns |  1.306 ns | 0.864 ns | 0.0477 |      - |     904 B |
| Collection_Pluck                 |   142.73 ns |  0.734 ns | 0.485 ns | 0.0479 |      - |     904 B |
| Linq_KeyBy                       |   669.53 ns |  5.568 ns | 3.683 ns | 0.1659 | 0.0019 |    3128 B |
| Collection_KeyBy                 | 1,025.20 ns | 14.179 ns | 9.379 ns | 0.1678 | 0.0019 |    3168 B |
| Linq_GroupBy                     | 1,047.11 ns |  6.126 ns | 4.052 ns | 0.2804 | 0.0019 |    5296 B |
| Collection_GroupBy               |   928.91 ns |  8.036 ns | 5.315 ns | 0.2260 | 0.0019 |    4256 B |
| Linq_Sum                         |    37.91 ns |  0.200 ns | 0.132 ns |      - |      - |         - |
| Collection_Sum                   |    47.14 ns |  0.139 ns | 0.092 ns |      - |      - |         - |
| Linq_Filter_Map_List             |   111.56 ns |  0.270 ns | 0.161 ns | 0.0191 |      - |     360 B |
| Collection_Filter_Map_Values     |   397.14 ns |  1.879 ns | 0.983 ns | 0.1407 | 0.0005 |    2656 B |
| LazyCollection_Filter_Map_ToList |   591.00 ns |  1.779 ns | 1.058 ns | 0.0896 |      - |    1696 B |
| Linq_SortBy_Take10               |   616.63 ns |  4.690 ns | 3.102 ns | 0.1068 |      - |    2024 B |
| Collection_SortBy_Take10         | 1,581.69 ns |  5.716 ns | 3.401 ns | 0.1469 |      - |    2792 B |
| Linq_Chunk10                     |   192.47 ns |  1.058 ns | 0.630 ns | 0.0761 | 0.0002 |    1432 B |
| Collection_Chunk10               |   425.80 ns |  3.530 ns | 2.101 ns | 0.1707 | 0.0014 |    3216 B |
