```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-FLNHXP : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Type                    | Method                  | Mean         | Error       | StdDev      | Gen0   | Allocated |
|------------------------ |------------------------ |-------------:|------------:|------------:|-------:|----------:|
| CacheArrayBenchmarks    | LaraNetGet              |     337.1 ns |     1.40 ns |     0.83 ns | 0.0482 |     304 B |
| CacheDatabaseBenchmarks | LaraNetGet              |  81,778.7 ns |   579.60 ns |   383.37 ns | 0.4883 |    3768 B |
| CacheFileBenchmarks     | LaraNetGet              |  18,223.2 ns |   112.06 ns |    58.61 ns | 0.3357 |    2136 B |
| CacheRedisBenchmarks    | LaraNetGet              |  69,093.0 ns |   440.78 ns |   262.30 ns | 0.1221 |    1152 B |
| CacheArrayBenchmarks    | LaraNetPut              |     260.1 ns |     0.80 ns |     0.53 ns | 0.0238 |     152 B |
| CacheDatabaseBenchmarks | LaraNetPut              | 158,242.1 ns | 1,551.15 ns | 1,025.99 ns | 0.4883 |    3947 B |
| CacheFileBenchmarks     | LaraNetPut              | 202,272.6 ns | 1,678.67 ns |   998.95 ns | 0.9766 |    6825 B |
| CacheRedisBenchmarks    | LaraNetPut              |  69,064.0 ns |   446.78 ns |   233.68 ns | 0.1221 |     776 B |
| CacheArrayBenchmarks    | LaraNetRememberHit      |     368.8 ns |     1.63 ns |     1.08 ns | 0.0482 |     304 B |
| CacheDatabaseBenchmarks | LaraNetRememberHit      |  83,871.6 ns |   458.29 ns |   272.72 ns | 0.6104 |    3856 B |
| CacheFileBenchmarks     | LaraNetRememberHit      |  18,099.7 ns |   151.07 ns |    89.90 ns | 0.3357 |    2224 B |
| CacheRedisBenchmarks    | LaraNetRememberHit      |  69,409.8 ns |   392.34 ns |   259.51 ns | 0.1221 |    1240 B |
| CacheArrayBenchmarks    | LaraNetRememberMiss     |     683.8 ns |     3.57 ns |     2.36 ns | 0.0858 |     544 B |
| CacheDatabaseBenchmarks | LaraNetRememberMiss     | 390,855.6 ns | 5,712.25 ns | 3,778.30 ns | 1.4648 |   10830 B |
| CacheFileBenchmarks     | LaraNetRememberMiss     | 265,507.0 ns |   873.94 ns |   578.06 ns | 1.4648 |   12025 B |
| CacheRedisBenchmarks    | LaraNetRememberMiss     | 186,841.5 ns | 1,155.58 ns |   764.35 ns | 0.4883 |    3073 B |
| CacheArrayBenchmarks    | DistributedGet          |     329.7 ns |     0.84 ns |     0.50 ns | 0.0801 |     504 B |
| CacheDatabaseBenchmarks | DistributedGet          | 175,253.6 ns |   800.61 ns |   476.43 ns | 0.9766 |    7179 B |
| CacheFileBenchmarks     | DistributedGet          |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedGet          |  70,080.8 ns |   533.99 ns |   317.77 ns | 0.1221 |    1504 B |
| CacheArrayBenchmarks    | DistributedPut          |     183.7 ns |     0.33 ns |     0.22 ns | 0.0560 |     352 B |
| CacheDatabaseBenchmarks | DistributedPut          | 165,435.4 ns | 4,579.67 ns | 3,029.17 ns | 0.9766 |    6321 B |
| CacheFileBenchmarks     | DistributedPut          |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedPut          |  72,060.9 ns |   403.42 ns |   266.84 ns | 0.2441 |    1579 B |
| CacheArrayBenchmarks    | DistributedRememberMiss |     276.6 ns |     0.35 ns |     0.21 ns | 0.1044 |     656 B |
| CacheDatabaseBenchmarks | DistributedRememberMiss | 496,443.0 ns | 6,260.59 ns | 4,141.00 ns | 1.9531 |   15387 B |
| CacheFileBenchmarks     | DistributedRememberMiss |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedRememberMiss | 192,433.6 ns |   600.03 ns |   396.89 ns | 0.4883 |    3049 B |
| CacheArrayBenchmarks    | HybridGet               |     510.1 ns |     0.75 ns |     0.39 ns | 0.0687 |     432 B |
| CacheDatabaseBenchmarks | HybridGet               |     516.5 ns |     2.28 ns |     1.51 ns | 0.0687 |     432 B |
| CacheFileBenchmarks     | HybridGet               |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridGet               |     516.7 ns |     0.67 ns |     0.35 ns | 0.0687 |     432 B |
| CacheArrayBenchmarks    | HybridPut               |   1,071.0 ns |    11.93 ns |     7.89 ns | 0.1659 |    1048 B |
| CacheDatabaseBenchmarks | HybridPut               | 171,814.9 ns |   624.34 ns |   326.54 ns | 1.2207 |    7681 B |
| CacheFileBenchmarks     | HybridPut               |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridPut               |  74,578.9 ns |   389.33 ns |   231.69 ns | 0.3662 |    2752 B |
| CacheArrayBenchmarks    | HybridRememberMiss      |   1,763.5 ns |    48.58 ns |    32.13 ns | 0.2213 |    1400 B |
| CacheDatabaseBenchmarks | HybridRememberMiss      | 319,864.9 ns | 2,287.26 ns | 1,361.11 ns | 1.9531 |   14197 B |
| CacheFileBenchmarks     | HybridRememberMiss      |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridRememberMiss      | 154,305.5 ns |   686.33 ns |   408.43 ns | 0.7324 |    4777 B |
| CacheArrayBenchmarks    | HybridL2Get             |     788.4 ns |     1.24 ns |     0.82 ns | 0.1421 |     896 B |
| CacheDatabaseBenchmarks | HybridL2Get             | 182,888.5 ns | 2,073.84 ns | 1,234.11 ns | 0.9766 |    7978 B |
| CacheFileBenchmarks     | HybridL2Get             |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2Get             |  71,944.9 ns |   350.72 ns |   208.71 ns | 0.2441 |    2264 B |
| CacheArrayBenchmarks    | HybridL2Put             |     256.1 ns |     0.68 ns |     0.45 ns | 0.1144 |     720 B |
| CacheDatabaseBenchmarks | HybridL2Put             | 171,011.5 ns | 1,079.80 ns |   642.57 ns | 0.9766 |    7353 B |
| CacheFileBenchmarks     | HybridL2Put             |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2Put             |  73,119.1 ns |   541.89 ns |   358.42 ns | 0.3662 |    2424 B |
| CacheArrayBenchmarks    | HybridL2RememberMiss    |     863.8 ns |     0.81 ns |     0.48 ns | 0.1650 |    1040 B |
| CacheDatabaseBenchmarks | HybridL2RememberMiss    | 317,983.6 ns |   927.93 ns |   485.33 ns | 1.9531 |   13962 B |
| CacheFileBenchmarks     | HybridL2RememberMiss    |           NA |          NA |          NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2RememberMiss    | 151,734.2 ns |   925.37 ns |   550.67 ns | 0.4883 |    4418 B |

Benchmarks with issues:
  CacheFileBenchmarks.DistributedGet: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.DistributedPut: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.DistributedRememberMiss: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridGet: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridPut: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridRememberMiss: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2Get: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2Put: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2RememberMiss: Job-FLNHXP(IterationCount=10, LaunchCount=1, WarmupCount=3)
