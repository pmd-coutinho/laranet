```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]   : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  ShortRun : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                  | Mean      | Error    | StdDev   | Gen0   | Allocated |
|------------------------ |----------:|---------:|---------:|-------:|----------:|
| Match_PlainGet          |  24.24 ns | 0.092 ns | 0.048 ns |      - |         - |
| Match_PlainGetDeep      |  35.30 ns | 0.058 ns | 0.035 ns |      - |         - |
| Match_Parameterized     |  37.97 ns | 0.083 ns | 0.055 ns |      - |         - |
| Match_ParameterizedDeep |  46.36 ns | 0.057 ns | 0.038 ns |      - |         - |
| Match_ConstrainedInt    |  29.79 ns | 0.076 ns | 0.050 ns |      - |         - |
| Match_ConstrainedGuid   |  43.21 ns | 0.096 ns | 0.063 ns |      - |         - |
| Match_FluentWhereNumber |  33.78 ns | 0.055 ns | 0.036 ns |      - |         - |
| Match_FluentWhereUuid   |  60.01 ns | 0.125 ns | 0.074 ns |      - |         - |
| Match_404               |  27.71 ns | 0.026 ns | 0.016 ns |      - |         - |
| Kernel_404              | 175.42 ns | 0.659 ns | 0.392 ns | 0.0317 |     200 B |
| Kernel_405_WithAllow    | 698.83 ns | 5.898 ns | 3.510 ns | 0.3405 |    2136 B |
| Kernel_Head             | 115.55 ns | 0.587 ns | 0.349 ns | 0.0317 |     200 B |
