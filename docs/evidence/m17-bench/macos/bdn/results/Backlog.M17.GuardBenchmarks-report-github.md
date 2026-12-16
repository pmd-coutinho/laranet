```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-KNEYRR : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean       | Error    | StdDev  | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------ |-----------:|---------:|--------:|------:|--------:|-------:|-------:|----------:|------------:|
| NoAuth            |   106.2 ns |  0.43 ns | 0.26 ns |  1.00 |    0.00 | 0.0764 |      - |     480 B |        1.00 |
| HandWrittenBearer |   652.2 ns |  2.64 ns | 1.74 ns |  6.14 |    0.02 | 0.0763 |      - |     480 B |        1.00 |
| TokenGuard        |   875.8 ns |  1.72 ns | 1.14 ns |  8.25 |    0.02 | 0.3910 | 0.0019 |    2456 B |        5.12 |
| SanctumGuard      | 1,172.3 ns | 10.93 ns | 7.23 ns | 11.04 |    0.07 | 0.4272 | 0.0019 |    2688 B |        5.60 |
