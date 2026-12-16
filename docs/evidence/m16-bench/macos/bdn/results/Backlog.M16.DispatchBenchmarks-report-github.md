```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-ZZJBYJ : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method           | Mean       | Error     | StdDev    | Ratio | Gen0   | Gen1   | Allocated | Alloc Ratio |
|----------------- |-----------:|----------:|----------:|------:|-------:|-------:|----------:|------------:|
| LaraNetDatabase  | 164.406 μs | 1.8724 μs | 0.9793 μs | 0.200 | 0.9766 |      - |    6.1 KB |        0.20 |
| LaraNetRedis     |  87.100 μs | 1.3377 μs | 0.8848 μs | 0.106 | 1.4648 |      - |   9.36 KB |        0.31 |
| LaraNetSync      |   2.282 μs | 0.0086 μs | 0.0057 μs | 0.003 | 0.5836 | 0.0038 |   3.59 KB |        0.12 |
| HangfirePostgres | 821.401 μs | 8.7028 μs | 5.7564 μs | 1.000 | 3.9063 |      - |  29.83 KB |        1.00 |
