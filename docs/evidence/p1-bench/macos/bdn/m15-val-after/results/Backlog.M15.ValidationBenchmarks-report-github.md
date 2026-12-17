```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-MQAGTV : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method          | Valid | Mean         | Error      | StdDev    | Ratio  | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------------- |------ |-------------:|-----------:|----------:|-------:|--------:|-------:|-------:|----------:|------------:|
| **HandWritten**     | **False** |    **42.208 ns** |  **0.2162 ns** | **0.1430 ns** |   **1.00** |    **0.00** | **0.0446** |      **-** |     **280 B** |        **1.00** |
| LaraNetRules    | False | 7,116.989 ns | 10.3283 ns | 6.1462 ns | 168.62 |    0.56 | 1.9531 | 0.0076 |   12296 B |       43.91 |
| Fluent          | False |   576.389 ns |  1.3992 ns | 0.9255 ns |  13.66 |    0.05 | 0.3796 | 0.0010 |    2384 B |        8.51 |
| DataAnnotations | False |   873.816 ns |  1.6739 ns | 1.1072 ns |  20.70 |    0.07 | 0.4053 | 0.0010 |    2544 B |        9.09 |
|                 |       |              |            |           |        |         |        |        |           |             |
| **HandWritten**     | **True**  |     **2.152 ns** |  **0.0061 ns** | **0.0040 ns** |   **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| LaraNetRules    | True  |   560.782 ns |  1.1964 ns | 0.7914 ns | 260.56 |    0.58 | 0.2737 |      - |    1720 B |          NA |
| Fluent          | True  |   131.934 ns |  0.3038 ns | 0.2009 ns |  61.30 |    0.14 | 0.0956 |      - |     600 B |          NA |
| DataAnnotations | True  |   821.537 ns |  1.2236 ns | 0.8093 ns | 381.72 |    0.77 | 0.2928 |      - |    1840 B |          NA |
