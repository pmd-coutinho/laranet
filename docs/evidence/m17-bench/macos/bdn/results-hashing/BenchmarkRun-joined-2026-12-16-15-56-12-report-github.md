```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-XMMIOX : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Type              | Method            | Mean     | Error   | StdDev  | Ratio | RatioSD | Gen0     | Gen1     | Gen2     | Allocated   | Alloc Ratio |
|------------------ |------------------ |---------:|--------:|--------:|------:|--------:|---------:|---------:|---------:|------------:|------------:|
| GuardBenchmarks   | NoAuth            |       NA |      NA |      NA |     ? |       ? |       NA |       NA |       NA |          NA |           ? |
| HashingBenchmarks | BcryptMake        | 261.3 ms | 0.64 ms | 0.42 ms |     ? |       ? |        - |        - |        - |     5.51 KB |           ? |
| GuardBenchmarks   | HandWrittenBearer |       NA |      NA |      NA |     ? |       ? |       NA |       NA |       NA |          NA |           ? |
| HashingBenchmarks | BcryptCheck       | 261.3 ms | 0.66 ms | 0.44 ms |     ? |       ? |        - |        - |        - |      5.5 KB |           ? |
| GuardBenchmarks   | TokenGuard        |       NA |      NA |      NA |     ? |       ? |       NA |       NA |       NA |          NA |           ? |
| HashingBenchmarks | Argon2idMake      | 257.0 ms | 4.55 ms | 3.01 ms |     ? |       ? | 500.0000 | 500.0000 | 500.0000 | 65552.39 KB |           ? |
| GuardBenchmarks   | SanctumGuard      |       NA |      NA |      NA |     ? |       ? |       NA |       NA |       NA |          NA |           ? |
| HashingBenchmarks | Argon2idCheck     | 257.2 ms | 4.84 ms | 2.88 ms |     ? |       ? | 500.0000 | 500.0000 | 500.0000 | 65552.91 KB |           ? |

Benchmarks with issues:
  GuardBenchmarks.NoAuth: Job-XMMIOX(IterationCount=10, LaunchCount=1, WarmupCount=3)
  GuardBenchmarks.HandWrittenBearer: Job-XMMIOX(IterationCount=10, LaunchCount=1, WarmupCount=3)
  GuardBenchmarks.TokenGuard: Job-XMMIOX(IterationCount=10, LaunchCount=1, WarmupCount=3)
  GuardBenchmarks.SanctumGuard: Job-XMMIOX(IterationCount=10, LaunchCount=1, WarmupCount=3)
