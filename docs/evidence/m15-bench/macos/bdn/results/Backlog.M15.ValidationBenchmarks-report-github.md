```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-MOVVIM : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method          | Valid | Mean          | Error      | StdDev     | Ratio    | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------------- |------ |--------------:|-----------:|-----------:|---------:|--------:|-------:|-------:|----------:|------------:|
| **HandWritten**     | **False** |     **43.354 ns** |  **0.1886 ns** |  **0.1247 ns** |     **1.00** |    **0.00** | **0.0446** |      **-** |     **280 B** |        **1.00** |
| LaraNetRules    | False | 11,659.448 ns | 75.5314 ns | 49.9594 ns |   268.94 |    1.32 | 3.4027 | 0.0458 |   21408 B |       76.46 |
| Fluent          | False |    595.520 ns |  6.0376 ns |  3.5929 ns |    13.74 |    0.09 | 0.3796 | 0.0010 |    2384 B |        8.51 |
| DataAnnotations | False |    907.582 ns |  6.8115 ns |  4.5054 ns |    20.93 |    0.11 | 0.4053 | 0.0010 |    2544 B |        9.09 |
|                 |       |               |            |            |          |         |        |        |           |             |
| **HandWritten**     | **True**  |      **2.205 ns** |  **0.0143 ns** |  **0.0094 ns** |     **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| LaraNetRules    | True  |  2,554.595 ns | 15.9966 ns |  9.5193 ns | 1,158.43 |    6.26 | 1.2054 | 0.0114 |    7568 B |          NA |
| Fluent          | True  |    138.821 ns |  0.8834 ns |  0.5843 ns |    62.95 |    0.36 | 0.0956 |      - |     600 B |          NA |
| DataAnnotations | True  |    818.096 ns |  3.1841 ns |  1.8948 ns |   370.98 |    1.72 | 0.2928 |      - |    1840 B |          NA |
