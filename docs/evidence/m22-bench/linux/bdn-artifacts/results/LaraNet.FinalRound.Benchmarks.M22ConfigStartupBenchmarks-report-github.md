```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                           | Mean           | Error          | StdDev         | Ratio  | RatioSD | Gen0    | Gen1    | Allocated | Alloc Ratio |
|--------------------------------- |---------------:|---------------:|---------------:|-------:|--------:|--------:|--------:|----------:|------------:|
| Build_MsConfiguration_JsonAndEnv |  26,081.419 ns |    245.9377 ns |    162.6725 ns |  1.000 |    0.01 |  4.7607 |  0.7324 |   89634 B |        1.00 |
| Build_LaraNet_NoEnvNoConfig      | 242,150.822 ns |  1,035.3099 ns |    684.7934 ns |  9.285 |    0.06 | 11.2305 | 10.7422 |  218854 B |        2.44 |
| Build_LaraNet_DotEnvAndConfig    | 317,123.654 ns | 29,823.3091 ns | 19,726.2725 ns | 12.159 |    0.72 | 17.5781 |  7.8125 |  354396 B |        3.95 |
| Build_LaraNet_ConfigCache        | 266,702.444 ns |  2,691.3189 ns |  1,780.1408 ns | 10.226 |    0.09 | 13.6719 |  8.7891 |  260685 B |        2.91 |
| Read_MsConfiguration             |      24.811 ns |      0.1864 ns |      0.1109 ns |  0.001 |    0.00 |       - |       - |         - |        0.00 |
| Read_LaraNet_ConfigRepository    |       4.795 ns |      0.0255 ns |      0.0169 ns |  0.000 |    0.00 |       - |       - |         - |        0.00 |
