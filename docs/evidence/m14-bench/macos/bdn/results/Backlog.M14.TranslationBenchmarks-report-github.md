```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-SSRKNM : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method              | Locale | Mean      | Error    | StdDev   | Gen0   | Allocated |
|-------------------- |------- |----------:|---------:|---------:|-------:|----------:|
| **LaraNetPlain**        | **en**     |  **27.15 ns** | **0.067 ns** | **0.040 ns** |      **-** |         **-** |
| ResxPlain           | en     |  60.41 ns | 0.099 ns | 0.065 ns | 0.0216 |     136 B |
| LaraNetPlaceholders | en     | 170.98 ns | 0.292 ns | 0.193 ns | 0.0100 |      64 B |
| ResxPlaceholders    | en     | 120.45 ns | 0.332 ns | 0.198 ns | 0.0355 |     224 B |
| LaraNetPlural       | en     | 379.06 ns | 1.065 ns | 0.705 ns | 0.1488 |     936 B |
| ResxPlural          | en     | 102.59 ns | 0.257 ns | 0.153 ns | 0.0408 |     256 B |
| **LaraNetPlain**        | **pt**     |  **34.14 ns** | **0.091 ns** | **0.060 ns** |      **-** |         **-** |
| ResxPlain           | pt     |  60.57 ns | 0.213 ns | 0.141 ns | 0.0216 |     136 B |
| LaraNetPlaceholders | pt     | 173.56 ns | 0.447 ns | 0.296 ns | 0.0100 |      64 B |
| ResxPlaceholders    | pt     | 118.86 ns | 0.502 ns | 0.332 ns | 0.0355 |     224 B |
| LaraNetPlural       | pt     | 412.60 ns | 2.059 ns | 1.362 ns | 0.1478 |     928 B |
| ResxPlural          | pt     | 101.15 ns | 0.569 ns | 0.376 ns | 0.0395 |     248 B |
