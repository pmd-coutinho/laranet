```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]   : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  ShortRun : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                         | Mean        | Error     | StdDev   | Gen0    | Gen1   | Allocated |
|------------------------------- |------------:|----------:|---------:|--------:|-------:|----------:|
| Single_PlainDto                |    204.8 ns |   0.81 ns |  0.43 ns |  0.0355 |      - |     224 B |
| Single_JsonResource            |    504.5 ns |   3.94 ns |  2.34 ns |  0.2708 | 0.0010 |    1704 B |
| Collection100_PlainDto         | 12,491.2 ns |  30.25 ns | 18.00 ns |  0.9918 | 0.0153 |    6248 B |
| Collection100_JsonResource     | 33,142.2 ns | 161.55 ns | 96.14 ns | 18.6157 | 3.1128 |  116896 B |
| Conditional_Admin_PlainDto     |    269.9 ns |   0.82 ns |  0.49 ns |  0.0391 |      - |     248 B |
| Conditional_Admin_JsonResource |    820.9 ns |  10.08 ns |  6.67 ns |  0.4807 | 0.0019 |    3016 B |
| Conditional_Guest_PlainDto     |    207.8 ns |   0.41 ns |  0.22 ns |  0.0393 |      - |     248 B |
| Conditional_Guest_JsonResource |    514.6 ns |   3.98 ns |  2.37 ns |  0.2813 |      - |    1768 B |
