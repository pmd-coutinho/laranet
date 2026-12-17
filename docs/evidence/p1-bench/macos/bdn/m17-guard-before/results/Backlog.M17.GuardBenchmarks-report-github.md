```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-TLZRCR : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean       | Error   | StdDev  | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------ |-----------:|--------:|--------:|------:|--------:|-------:|-------:|----------:|------------:|
| NoAuth            |   103.4 ns | 0.26 ns | 0.15 ns |  1.00 |    0.00 | 0.0764 |      - |     480 B |        1.00 |
| HandWrittenBearer |   635.6 ns | 0.35 ns | 0.18 ns |  6.14 |    0.01 | 0.0763 |      - |     480 B |        1.00 |
| TokenGuard        |   857.9 ns | 1.70 ns | 1.13 ns |  8.29 |    0.02 | 0.3910 | 0.0019 |    2456 B |        5.12 |
| SanctumGuard      | 1,138.6 ns | 1.52 ns | 1.00 ns | 11.01 |    0.02 | 0.4272 | 0.0019 |    2688 B |        5.60 |
