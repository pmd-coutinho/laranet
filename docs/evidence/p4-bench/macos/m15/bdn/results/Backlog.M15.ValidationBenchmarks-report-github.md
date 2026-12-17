```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-NMVNNX : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method          | Valid | Mean       | Error     | StdDev    | Ratio  | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------------- |------ |-----------:|----------:|----------:|-------:|--------:|-------:|-------:|----------:|------------:|
| **HandWritten**     | **False** |  **40.350 ns** | **0.2253 ns** | **0.1490 ns** |   **1.00** |    **0.00** | **0.0446** |      **-** |     **280 B** |        **1.00** |
| LaraNetRules    | False | 604.527 ns | 2.6755 ns | 1.7697 ns |  14.98 |    0.07 | 0.2785 | 0.0010 |    1752 B |        6.26 |
| Fluent          | False | 574.002 ns | 1.2307 ns | 0.7324 ns |  14.23 |    0.05 | 0.3796 | 0.0010 |    2384 B |        8.51 |
| DataAnnotations | False | 877.093 ns | 2.7156 ns | 1.7962 ns |  21.74 |    0.09 | 0.4053 | 0.0010 |    2544 B |        9.09 |
|                 |       |            |           |           |        |         |        |        |           |             |
| **HandWritten**     | **True**  |   **2.174 ns** | **0.0038 ns** | **0.0022 ns** |   **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| LaraNetRules    | True  | 325.040 ns | 0.5699 ns | 0.3769 ns | 149.51 |    0.22 | 0.0482 |      - |     304 B |          NA |
| Fluent          | True  | 133.497 ns | 0.4114 ns | 0.2448 ns |  61.41 |    0.12 | 0.0956 |      - |     600 B |          NA |
| DataAnnotations | True  | 773.278 ns | 0.7085 ns | 0.4216 ns | 355.69 |    0.39 | 0.2928 |      - |    1840 B |          NA |
