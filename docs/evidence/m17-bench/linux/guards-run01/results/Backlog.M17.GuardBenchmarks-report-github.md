```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-UFVHHY : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method                   | Mean       | Error    | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |-----------:|---------:|--------:|------:|--------:|-------:|----------:|------------:|
| NoAuth                   |   221.2 ns |  2.07 ns | 1.23 ns |  1.00 |    0.01 | 0.0391 |     736 B |        1.00 |
| HandWrittenBearer        | 1,185.0 ns | 11.85 ns | 7.05 ns |  5.36 |    0.04 | 0.0381 |     736 B |        1.00 |
| TokenGuard               |   851.5 ns |  5.53 ns | 3.29 ns |  3.85 |    0.02 | 0.0610 |    1152 B |        1.57 |
| SanctumGuard             |   983.6 ns |  7.83 ns | 5.18 ns |  4.45 |    0.03 | 0.0572 |    1112 B |        1.51 |
| HandWrittenBearerClosure | 1,147.6 ns |  4.42 ns | 2.31 ns |  5.19 |    0.03 | 0.0267 |     528 B |        0.72 |
| TokenGuardClosure        |   781.0 ns |  5.27 ns | 3.13 ns |  3.53 |    0.02 | 0.0591 |    1128 B |        1.53 |
| SanctumGuardClosure      |   936.4 ns |  5.04 ns | 3.33 ns |  4.23 |    0.03 | 0.0572 |    1088 B |        1.48 |
