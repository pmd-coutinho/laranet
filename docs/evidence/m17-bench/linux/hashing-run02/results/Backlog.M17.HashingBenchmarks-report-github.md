```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-QZPKOY : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method        | Mean      | Error    | StdDev   | Allocated |
|-------------- |----------:|---------:|---------:|----------:|
| BcryptMake    | 165.75 ms | 1.013 ms | 0.670 ms |    5.4 KB |
| BcryptCheck   | 165.51 ms | 0.970 ms | 0.641 ms |   5.39 KB |
| Argon2idMake  |  78.56 ms | 1.583 ms | 1.047 ms |  15.82 KB |
| Argon2idCheck |  77.58 ms | 0.992 ms | 0.656 ms |  16.35 KB |
