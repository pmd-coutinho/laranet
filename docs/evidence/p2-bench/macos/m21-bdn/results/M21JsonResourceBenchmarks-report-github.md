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
| Single_PlainDto                |    199.9 ns |  0.91 ns |  0.54 ns | 0.0355 |      - |     224 B |
| Single_JsonResource            |    288.5 ns |  4.09 ns |  2.70 ns | 0.0801 |      - |     504 B |
| Collection100_PlainDto         | 12,211.2 ns | 20.65 ns | 13.66 ns | 0.9918 | 0.0153 |    6248 B |
| Collection100_JsonResource     | 17,200.0 ns | 63.87 ns | 42.24 ns | 5.4016 | 0.4578 |   34016 B |
| Conditional_Admin_PlainDto     |    267.5 ns |  0.64 ns |  0.38 ns | 0.0391 |      - |     248 B |
| Conditional_Admin_JsonResource |    419.2 ns |  2.93 ns |  1.94 ns | 0.1311 |      - |     824 B |
| Conditional_Guest_PlainDto     |    201.4 ns |  1.66 ns |  1.10 ns | 0.0393 |      - |     248 B |
| Conditional_Guest_JsonResource |    287.4 ns |  3.45 ns |  2.28 ns | 0.0901 |      - |     568 B |
