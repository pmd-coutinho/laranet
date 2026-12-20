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
| Linq_Pluck                       |   270.64 ns |  1.372 ns | 0.816 ns | 0.0477 |      - |     904 B |
| Collection_Pluck                 |   141.43 ns |  0.601 ns | 0.358 ns | 0.0479 |      - |     904 B |
| Linq_KeyBy                       |   668.01 ns |  5.527 ns | 2.891 ns | 0.1659 | 0.0019 |    3128 B |
| Collection_KeyBy                 |   863.34 ns |  9.584 ns | 6.339 ns | 0.1678 | 0.0019 |    3168 B |
| Linq_GroupBy                     | 1,029.91 ns | 10.486 ns | 6.936 ns | 0.2804 | 0.0019 |    5296 B |
| Collection_GroupBy               |   945.46 ns |  2.661 ns | 1.392 ns | 0.2260 | 0.0019 |    4256 B |
| Linq_Sum                         |    38.28 ns |  0.296 ns | 0.196 ns |      - |      - |         - |
| Collection_Sum                   |    47.35 ns |  0.118 ns | 0.078 ns |      - |      - |         - |
| Linq_Filter_Map_List             |   111.18 ns |  1.747 ns | 1.156 ns | 0.0191 |      - |     360 B |
| Collection_Filter_Map_Values     |   399.00 ns |  4.160 ns | 2.752 ns | 0.1407 | 0.0005 |    2656 B |
| LazyCollection_Filter_Map_ToList |   588.45 ns |  1.827 ns | 1.209 ns | 0.0896 |      - |    1696 B |
| Linq_SortBy_Take10               |   634.20 ns |  4.603 ns | 3.044 ns | 0.1068 |      - |    2024 B |
| Collection_SortBy_Take10         | 1,625.92 ns |  7.373 ns | 4.387 ns | 0.1469 |      - |    2792 B |
| Linq_Chunk10                     |   193.76 ns |  1.609 ns | 1.064 ns | 0.0761 | 0.0002 |    1432 B |
| Collection_Chunk10               |   428.38 ns |  1.438 ns | 0.856 ns | 0.1707 | 0.0014 |    3216 B |
