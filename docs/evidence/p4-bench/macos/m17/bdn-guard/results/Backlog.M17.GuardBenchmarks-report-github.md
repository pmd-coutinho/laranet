```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-OBBCWC : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean     | Error   | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------ |---------:|--------:|--------:|------:|--------:|-------:|----------:|------------:|
| NoAuth            | 106.3 ns | 0.72 ns | 0.47 ns |  1.00 |    0.01 | 0.0829 |     520 B |        1.00 |
| HandWrittenBearer | 632.3 ns | 2.79 ns | 1.66 ns |  5.95 |    0.03 | 0.0820 |     520 B |        1.00 |
| TokenGuard        | 575.3 ns | 1.15 ns | 0.68 ns |  5.41 |    0.02 | 0.1822 |    1144 B |        2.20 |
| SanctumGuard      | 867.2 ns | 1.39 ns | 0.92 ns |  8.16 |    0.04 | 0.1841 |    1160 B |        2.23 |
