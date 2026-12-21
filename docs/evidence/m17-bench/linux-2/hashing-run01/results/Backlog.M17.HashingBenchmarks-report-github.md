```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-AGYGWF : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3

```
| Method        | Mean      | Error    | StdDev   | Allocated |
|-------------- |----------:|---------:|---------:|----------:|
| BcryptMake    | 133.98 ms | 1.519 ms | 0.904 ms |         - |
| BcryptCheck   | 134.02 ms | 1.028 ms | 0.612 ms |         - |
| Argon2idMake  |  76.58 ms | 0.896 ms | 0.533 ms |   16202 B |
| Argon2idCheck |  79.41 ms | 2.483 ms | 1.642 ms |   16738 B |
