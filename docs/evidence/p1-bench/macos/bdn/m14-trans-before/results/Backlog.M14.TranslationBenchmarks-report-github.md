```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-QYYJJT : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Method              | Locale | Mean      | Error    | StdDev   | Gen0   | Allocated |
|-------------------- |------- |----------:|---------:|---------:|-------:|----------:|
| **LaraNetPlain**        | **en**     |  **25.76 ns** | **0.051 ns** | **0.034 ns** |      **-** |         **-** |
| ResxPlain           | en     |  58.86 ns | 0.131 ns | 0.087 ns | 0.0216 |     136 B |
| LaraNetPlaceholders | en     | 168.17 ns | 0.096 ns | 0.057 ns | 0.0100 |      64 B |
| ResxPlaceholders    | en     | 118.14 ns | 0.100 ns | 0.066 ns | 0.0355 |     224 B |
| LaraNetPlural       | en     | 371.42 ns | 0.712 ns | 0.471 ns | 0.1488 |     936 B |
| ResxPlural          | en     |  99.75 ns | 0.213 ns | 0.127 ns | 0.0408 |     256 B |
| **LaraNetPlain**        | **pt**     |  **34.45 ns** | **0.069 ns** | **0.041 ns** |      **-** |         **-** |
| ResxPlain           | pt     |  59.04 ns | 0.188 ns | 0.112 ns | 0.0216 |     136 B |
| LaraNetPlaceholders | pt     | 170.20 ns | 0.223 ns | 0.133 ns | 0.0100 |      64 B |
| ResxPlaceholders    | pt     | 115.76 ns | 0.261 ns | 0.137 ns | 0.0356 |     224 B |
| LaraNetPlural       | pt     | 391.31 ns | 0.399 ns | 0.237 ns | 0.1478 |     928 B |
| ResxPlural          | pt     |  98.56 ns | 0.231 ns | 0.121 ns | 0.0395 |     248 B |
