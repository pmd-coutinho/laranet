```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]   : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  ShortRun : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                  | Mean     | Error    | StdDev   | Gen0   | Allocated |
|------------------------ |---------:|---------:|---------:|-------:|----------:|
| Match_PlainGet          | 23.07 ns | 0.034 ns | 0.020 ns |      - |         - |
| Match_PlainGetDeep      | 34.70 ns | 0.106 ns | 0.063 ns |      - |         - |
| Match_Parameterized     | 36.78 ns | 0.088 ns | 0.046 ns |      - |         - |
| Match_ParameterizedDeep | 45.31 ns | 0.057 ns | 0.030 ns |      - |         - |
| Match_ConstrainedInt    | 29.64 ns | 0.071 ns | 0.042 ns |      - |         - |
| Match_ConstrainedGuid   | 42.53 ns | 0.108 ns | 0.056 ns |      - |         - |
| Match_404               | 27.51 ns | 0.082 ns | 0.043 ns |      - |         - |
| Kernel_404              | 90.67 ns | 0.858 ns | 0.511 ns | 0.0318 |     200 B |
| Kernel_405_WithAllow    | 68.55 ns | 1.116 ns | 0.664 ns | 0.0318 |     200 B |
| Kernel_Head             | 65.24 ns | 0.704 ns | 0.419 ns | 0.0318 |     200 B |
