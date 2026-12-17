```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-WFBSZE : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method        | Mean     | Error   | StdDev  | Allocated |
|-------------- |---------:|--------:|--------:|----------:|
| BcryptMake    | 256.1 ms | 0.17 ms | 0.09 ms |   5.65 KB |
| BcryptCheck   | 256.3 ms | 0.29 ms | 0.19 ms |  11.66 KB |
| Argon2idMake  | 224.9 ms | 0.35 ms | 0.21 ms |  16.01 KB |
| Argon2idCheck | 224.2 ms | 0.67 ms | 0.40 ms |  16.54 KB |
