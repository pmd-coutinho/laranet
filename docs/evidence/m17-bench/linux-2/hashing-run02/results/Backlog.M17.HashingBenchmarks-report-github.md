```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-XBPCPV : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3

```
| Method        | Mean      | Error    | StdDev   | Allocated |
|-------------- |----------:|---------:|---------:|----------:|
| BcryptMake    | 134.61 ms | 1.764 ms | 1.167 ms |         - |
| BcryptCheck   | 135.86 ms | 2.268 ms | 1.500 ms |         - |
| Argon2idMake  |  78.35 ms | 0.603 ms | 0.399 ms |   16202 B |
| Argon2idCheck |  78.21 ms | 0.607 ms | 0.361 ms |   16738 B |
