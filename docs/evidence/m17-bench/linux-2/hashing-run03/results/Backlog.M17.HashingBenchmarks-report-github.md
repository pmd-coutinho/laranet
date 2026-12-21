```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-QQAEDO : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3

```
| Method        | Mean      | Error    | StdDev   | Allocated |
|-------------- |----------:|---------:|---------:|----------:|
| BcryptMake    | 135.77 ms | 2.518 ms | 1.666 ms |         - |
| BcryptCheck   | 135.86 ms | 1.840 ms | 1.217 ms |         - |
| Argon2idMake  |  76.49 ms | 1.335 ms | 0.795 ms |   16161 B |
| Argon2idCheck |  78.35 ms | 2.030 ms | 1.343 ms |   16738 B |
