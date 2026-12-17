```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-QYMJGW : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean     | Error   | StdDev  | Ratio | Gen0   | Allocated | Alloc Ratio |
|------------------ |---------:|--------:|--------:|------:|-------:|----------:|------------:|
| NoAuth            | 100.8 ns | 0.15 ns | 0.09 ns |  1.00 | 0.0802 |     504 B |        1.00 |
| HandWrittenBearer | 641.0 ns | 2.21 ns | 1.32 ns |  6.36 | 0.0801 |     504 B |        1.00 |
| TokenGuard        | 600.6 ns | 1.04 ns | 0.69 ns |  5.96 | 0.2012 |    1264 B |        2.51 |
| SanctumGuard      | 929.1 ns | 1.98 ns | 1.31 ns |  9.22 | 0.2022 |    1272 B |        2.52 |
