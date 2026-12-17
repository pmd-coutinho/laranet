```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]   : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  ShortRun : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                         | Mean        | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------------------- |------------:|---------:|---------:|-------:|-------:|----------:|
| Single_PlainDto                |    199.3 ns |  0.38 ns |  0.25 ns | 0.0355 |      - |     224 B |
| Single_JsonResource            |    253.6 ns |  0.45 ns |  0.27 ns | 0.0625 |      - |     392 B |
| Collection100_PlainDto         | 12,271.5 ns | 21.44 ns | 12.76 ns | 0.9918 | 0.0153 |    6248 B |
| Collection100_JsonResource     | 12,553.3 ns | 17.40 ns | 11.51 ns | 3.2654 | 0.1221 |   20512 B |
| Conditional_Admin_PlainDto     |    282.8 ns |  1.05 ns |  0.63 ns | 0.0391 |      - |     248 B |
| Conditional_Admin_JsonResource |    389.1 ns |  1.20 ns |  0.79 ns | 0.1159 |      - |     728 B |
| Conditional_Guest_PlainDto     |    205.1 ns |  0.92 ns |  0.61 ns | 0.0393 |      - |     248 B |
| Conditional_Guest_JsonResource |    262.4 ns |  1.01 ns |  0.67 ns | 0.0725 |      - |     456 B |
