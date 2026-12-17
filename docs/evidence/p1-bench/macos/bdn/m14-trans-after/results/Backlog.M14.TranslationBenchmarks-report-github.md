```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-AGFUED : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method              | Locale | Mean      | Error    | StdDev   | Gen0   | Allocated |
|-------------------- |------- |----------:|---------:|---------:|-------:|----------:|
| **LaraNetPlain**        | **en**     |  **24.64 ns** | **0.042 ns** | **0.025 ns** |      **-** |         **-** |
| ResxPlain           | en     |  58.99 ns | 0.045 ns | 0.026 ns | 0.0216 |     136 B |
| LaraNetPlaceholders | en     | 157.69 ns | 0.240 ns | 0.143 ns | 0.0100 |      64 B |
| ResxPlaceholders    | en     | 116.24 ns | 0.206 ns | 0.136 ns | 0.0356 |     224 B |
| LaraNetPlural       | en     |  82.77 ns | 0.156 ns | 0.103 ns | 0.0101 |      64 B |
| ResxPlural          | en     |  99.97 ns | 0.969 ns | 0.507 ns | 0.0408 |     256 B |
| **LaraNetPlain**        | **pt**     |  **31.71 ns** | **0.220 ns** | **0.146 ns** |      **-** |         **-** |
| ResxPlain           | pt     |  58.51 ns | 0.287 ns | 0.190 ns | 0.0216 |     136 B |
| LaraNetPlaceholders | pt     | 162.82 ns | 0.136 ns | 0.081 ns | 0.0100 |      64 B |
| ResxPlaceholders    | pt     | 116.56 ns | 0.187 ns | 0.123 ns | 0.0356 |     224 B |
| LaraNetPlural       | pt     |  79.85 ns | 0.026 ns | 0.015 ns | 0.0088 |      56 B |
| ResxPlural          | pt     |  98.46 ns | 0.234 ns | 0.139 ns | 0.0395 |     248 B |
