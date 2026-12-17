```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-EMKVRU : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method          | Valid | Mean          | Error      | StdDev     | Ratio    | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------------- |------ |--------------:|-----------:|-----------:|---------:|--------:|-------:|-------:|----------:|------------:|
| **HandWritten**     | **False** |     **41.888 ns** |  **0.2975 ns** |  **0.1968 ns** |     **1.00** |    **0.01** | **0.0446** |      **-** |     **280 B** |        **1.00** |
| LaraNetRules    | False | 12,284.081 ns | 39.7012 ns | 23.6255 ns |   293.26 |    1.42 | 3.4027 | 0.0458 |   21408 B |       76.46 |
| Fluent          | False |    587.094 ns |  1.2517 ns |  0.7449 ns |    14.02 |    0.07 | 0.3796 | 0.0010 |    2384 B |        8.51 |
| DataAnnotations | False |    876.760 ns |  1.5655 ns |  0.8188 ns |    20.93 |    0.10 | 0.4053 | 0.0010 |    2544 B |        9.09 |
|                 |       |               |            |            |          |         |        |        |           |             |
| **HandWritten**     | **True**  |      **2.155 ns** |  **0.0085 ns** |  **0.0051 ns** |     **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| LaraNetRules    | True  |  2,479.699 ns |  5.8874 ns |  3.8942 ns | 1,150.47 |    3.09 | 1.2054 | 0.0114 |    7568 B |          NA |
| Fluent          | True  |    132.984 ns |  0.5354 ns |  0.3186 ns |    61.70 |    0.20 | 0.0956 |      - |     600 B |          NA |
| DataAnnotations | True  |    806.881 ns |  1.0506 ns |  0.5495 ns |   374.36 |    0.87 | 0.2928 |      - |    1840 B |          NA |
