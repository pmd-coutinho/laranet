```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-ISCNZT : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method                   | Mean       | Error   | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |-----------:|--------:|--------:|------:|--------:|-------:|----------:|------------:|
| NoAuth                   |   248.1 ns | 2.48 ns | 1.64 ns |  1.00 |    0.01 | 0.0391 |     736 B |        1.00 |
| HandWrittenBearer        | 1,203.5 ns | 4.71 ns | 3.11 ns |  4.85 |    0.03 | 0.0381 |     736 B |        1.00 |
| TokenGuard               |   844.2 ns | 4.03 ns | 2.40 ns |  3.40 |    0.02 | 0.0610 |    1152 B |        1.57 |
| SanctumGuard             |   999.2 ns | 7.04 ns | 4.19 ns |  4.03 |    0.03 | 0.0572 |    1112 B |        1.51 |
| HandWrittenBearerClosure | 1,201.7 ns | 6.47 ns | 4.28 ns |  4.84 |    0.03 | 0.0267 |     528 B |        0.72 |
| TokenGuardClosure        |   804.8 ns | 2.93 ns | 1.74 ns |  3.24 |    0.02 | 0.0591 |    1128 B |        1.53 |
| SanctumGuardClosure      |   966.0 ns | 6.75 ns | 4.02 ns |  3.89 |    0.03 | 0.0572 |    1088 B |        1.48 |
