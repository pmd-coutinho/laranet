```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-BEBKDJ : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3

```
| Method                   | Mean       | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |-----------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| NoAuth                   |   233.5 ns |  1.70 ns |  1.13 ns |  1.00 |    0.01 | 0.0391 |     736 B |        1.00 |
| HandWrittenBearer        | 1,197.4 ns |  5.47 ns |  3.26 ns |  5.13 |    0.03 | 0.0381 |     736 B |        1.00 |
| TokenGuard               |   847.2 ns |  3.58 ns |  2.37 ns |  3.63 |    0.02 | 0.0591 |    1128 B |        1.53 |
| SanctumGuard             | 1,011.2 ns |  5.92 ns |  3.53 ns |  4.33 |    0.02 | 0.0572 |    1088 B |        1.48 |
| HandWrittenBearerClosure | 1,155.3 ns |  7.14 ns |  4.25 ns |  4.95 |    0.03 | 0.0267 |     528 B |        0.72 |
| TokenGuardClosure        |   780.9 ns |  5.64 ns |  3.35 ns |  3.34 |    0.02 | 0.0486 |     920 B |        1.25 |
| SanctumGuardClosure      |   933.3 ns | 32.30 ns | 21.37 ns |  4.00 |    0.09 | 0.0467 |     880 B |        1.20 |
