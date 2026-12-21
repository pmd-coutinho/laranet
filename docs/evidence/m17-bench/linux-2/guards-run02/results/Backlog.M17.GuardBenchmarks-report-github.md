```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-AKFSNY : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3

```
| Method                   | Mean       | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |-----------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| NoAuth                   |   239.7 ns |  1.23 ns |  0.73 ns |  1.00 |    0.00 | 0.0391 |     736 B |        1.00 |
| HandWrittenBearer        | 1,224.9 ns |  4.27 ns |  2.83 ns |  5.11 |    0.02 | 0.0381 |     736 B |        1.00 |
| TokenGuard               |   850.3 ns |  3.55 ns |  2.35 ns |  3.55 |    0.01 | 0.0591 |    1128 B |        1.53 |
| SanctumGuard             | 1,014.1 ns | 39.25 ns | 25.96 ns |  4.23 |    0.10 | 0.0572 |    1088 B |        1.48 |
| HandWrittenBearerClosure | 1,166.2 ns |  4.59 ns |  3.04 ns |  4.87 |    0.02 | 0.0267 |     528 B |        0.72 |
| TokenGuardClosure        |   791.9 ns |  4.66 ns |  3.08 ns |  3.30 |    0.02 | 0.0486 |     920 B |        1.25 |
| SanctumGuardClosure      |   924.7 ns |  6.71 ns |  4.44 ns |  3.86 |    0.02 | 0.0467 |     880 B |        1.20 |
