```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-NJZUZZ : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean     | Error   | StdDev  | Ratio | Gen0     | Gen1    | Allocated | Alloc Ratio |
|------------------ |---------:|--------:|--------:|------:|---------:|--------:|----------:|------------:|
| RenderHtml        | 147.9 μs | 0.54 μs | 0.32 μs |  1.00 |  61.5234 | 13.6719 | 377.95 KB |        1.00 |
| SendToArrayMailer | 279.2 μs | 0.97 μs | 0.64 μs |  1.89 | 150.8789 | 37.5977 | 925.17 KB |        2.45 |
