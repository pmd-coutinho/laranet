```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-XAGBDY : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method                   | Mean       | Error   | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |-----------:|--------:|--------:|------:|--------:|-------:|----------:|------------:|
| NoAuth                   |   230.6 ns | 0.86 ns | 0.57 ns |  1.00 |    0.00 | 0.0391 |     736 B |        1.00 |
| HandWrittenBearer        | 1,209.8 ns | 6.81 ns | 4.50 ns |  5.25 |    0.02 | 0.0381 |     736 B |        1.00 |
| TokenGuard               |   874.1 ns | 4.20 ns | 2.50 ns |  3.79 |    0.01 | 0.0610 |    1152 B |        1.57 |
| SanctumGuard             |   996.1 ns | 2.35 ns | 1.23 ns |  4.32 |    0.01 | 0.0572 |    1112 B |        1.51 |
| HandWrittenBearerClosure | 1,154.8 ns | 5.95 ns | 3.93 ns |  5.01 |    0.02 | 0.0267 |     528 B |        0.72 |
| TokenGuardClosure        |   795.8 ns | 9.11 ns | 6.02 ns |  3.45 |    0.03 | 0.0591 |    1128 B |        1.53 |
| SanctumGuardClosure      |   970.6 ns | 7.67 ns | 4.57 ns |  4.21 |    0.02 | 0.0572 |    1088 B |        1.48 |
