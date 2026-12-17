```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-WUZAGR : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean     | Error   | StdDev  | Ratio | Gen0     | Gen1    | Allocated  | Alloc Ratio |
|------------------ |---------:|--------:|--------:|------:|---------:|--------:|-----------:|------------:|
| RenderHtml        | 304.0 μs | 1.21 μs | 0.72 μs |  1.00 | 113.2813 | 26.8555 |  694.41 KB |        1.00 |
| SendToArrayMailer | 436.7 μs | 2.02 μs | 1.34 μs |  1.44 | 202.1484 | 58.5938 | 1241.71 KB |        1.79 |
