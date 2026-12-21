```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-HXLCUK : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3

```
| Method                   | Mean       | Error   | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |-----------:|--------:|--------:|------:|--------:|-------:|----------:|------------:|
| NoAuth                   |   239.5 ns | 0.76 ns | 0.45 ns |  1.00 |    0.00 | 0.0391 |     736 B |        1.00 |
| HandWrittenBearer        | 1,230.8 ns | 4.98 ns | 2.96 ns |  5.14 |    0.01 | 0.0381 |     736 B |        1.00 |
| TokenGuard               |   859.1 ns | 9.19 ns | 6.08 ns |  3.59 |    0.03 | 0.0591 |    1128 B |        1.53 |
| SanctumGuard             |   998.1 ns | 7.23 ns | 3.78 ns |  4.17 |    0.02 | 0.0572 |    1088 B |        1.48 |
| HandWrittenBearerClosure | 1,185.7 ns | 4.07 ns | 2.42 ns |  4.95 |    0.01 | 0.0267 |     528 B |        0.72 |
| TokenGuardClosure        |   807.1 ns | 4.73 ns | 2.47 ns |  3.37 |    0.01 | 0.0486 |     920 B |        1.25 |
| SanctumGuardClosure      |   938.4 ns | 2.47 ns | 1.47 ns |  3.92 |    0.01 | 0.0467 |     880 B |        1.20 |
