```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-TLUKSY : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method            | Mean      | Error    | StdDev   | Ratio | Gen0     | Gen1    | Allocated | Alloc Ratio |
|------------------ |----------:|---------:|---------:|------:|---------:|--------:|----------:|------------:|
| RenderHtml        | 306.10 μs | 1.933 μs | 1.279 μs |  1.00 | 112.7930 | 27.8320 | 694.08 KB |        1.00 |
| SendToArrayMailer | 448.79 μs | 2.185 μs | 1.445 μs |  1.47 | 202.1484 | 58.5938 | 1241.9 KB |        1.79 |
| QueueOnDatabase   | 180.93 μs | 3.541 μs | 2.342 μs |  0.59 |   1.9531 |       - |  12.79 KB |        0.02 |
| QueueOnRedis      |  90.69 μs | 1.346 μs | 0.704 μs |  0.30 |   2.9297 |       - |  18.42 KB |        0.03 |
