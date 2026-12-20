```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-GRPOSS : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method        | Mean      | Error    | StdDev   | Allocated |
|-------------- |----------:|---------:|---------:|----------:|
| BcryptMake    | 165.01 ms | 1.218 ms | 0.805 ms |   5.48 KB |
| BcryptCheck   | 165.52 ms | 2.269 ms | 1.350 ms |   5.47 KB |
| Argon2idMake  |  79.13 ms | 3.492 ms | 2.310 ms |  15.82 KB |
| Argon2idCheck |  77.79 ms | 1.241 ms | 0.739 ms |  16.35 KB |
