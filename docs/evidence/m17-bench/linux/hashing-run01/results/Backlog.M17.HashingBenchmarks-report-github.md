```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-UGGWJG : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method        | Mean      | Error    | StdDev   | Allocated |
|-------------- |----------:|---------:|---------:|----------:|
| BcryptMake    | 165.69 ms | 1.998 ms | 1.322 ms |    5.4 KB |
| BcryptCheck   | 165.57 ms | 1.739 ms | 1.150 ms |   5.39 KB |
| Argon2idMake  |  78.88 ms | 1.989 ms | 1.316 ms |  15.78 KB |
| Argon2idCheck |  77.88 ms | 0.683 ms | 0.452 ms |  16.35 KB |
