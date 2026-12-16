```

BenchmarkDotNet v0.14.0, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M1 Pro, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.405
  [Host]     : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD
  Job-PXRVUU : .NET 10.0.16 (10.0.1626.57010), Arm64 RyuJIT AdvSIMD

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Type                    | Method                  | Mean         | Error        | StdDev       | Gen0   | Allocated |
|------------------------ |------------------------ |-------------:|-------------:|-------------:|-------:|----------:|
| CacheArrayBenchmarks    | LaraNetGet              |     356.4 ns |      1.04 ns |      0.69 ns | 0.0482 |     304 B |
| CacheDatabaseBenchmarks | LaraNetGet              |  87,195.6 ns |    447.80 ns |    234.21 ns | 0.7324 |    4848 B |
| CacheFileBenchmarks     | LaraNetGet              |  20,580.6 ns |    318.41 ns |    210.61 ns | 0.3357 |    2136 B |
| CacheRedisBenchmarks    | LaraNetGet              |  74,059.2 ns |    805.15 ns |    479.13 ns | 0.1221 |    1152 B |
| CacheArrayBenchmarks    | LaraNetPut              |     217.9 ns |      0.37 ns |      0.22 ns | 0.0241 |     152 B |
| CacheDatabaseBenchmarks | LaraNetPut              | 158,150.2 ns |  1,256.80 ns |    657.33 ns | 0.7324 |    5394 B |
| CacheFileBenchmarks     | LaraNetPut              | 211,247.4 ns |  5,339.88 ns |  3,532.00 ns | 0.9766 |    6825 B |
| CacheRedisBenchmarks    | LaraNetPut              |  73,792.1 ns |    452.22 ns |    299.12 ns | 0.1221 |     776 B |
| CacheArrayBenchmarks    | LaraNetRememberHit      |     363.5 ns |      1.91 ns |      1.26 ns | 0.0482 |     304 B |
| CacheDatabaseBenchmarks | LaraNetRememberHit      |  89,436.4 ns |    465.78 ns |    243.61 ns | 0.7324 |    4928 B |
| CacheFileBenchmarks     | LaraNetRememberHit      |  20,592.3 ns |    373.25 ns |    246.88 ns | 0.3357 |    2216 B |
| CacheRedisBenchmarks    | LaraNetRememberHit      |  75,893.5 ns |  1,654.23 ns |    984.41 ns | 0.1221 |    1232 B |
| CacheArrayBenchmarks    | LaraNetRememberMiss     |     619.6 ns |      3.57 ns |      2.36 ns | 0.1154 |     728 B |
| CacheDatabaseBenchmarks | LaraNetRememberMiss     | 487,179.6 ns | 10,817.82 ns |  7,155.32 ns | 1.9531 |   16611 B |
| CacheFileBenchmarks     | LaraNetRememberMiss     | 292,808.5 ns |  5,892.67 ns |  3,506.64 ns | 1.9531 |   13849 B |
| CacheRedisBenchmarks    | LaraNetRememberMiss     | 265,757.7 ns |  2,042.33 ns |  1,350.87 ns | 0.4883 |    3801 B |
| CacheArrayBenchmarks    | DistributedGet          |     353.7 ns |      0.53 ns |      0.35 ns | 0.0801 |     504 B |
| CacheDatabaseBenchmarks | DistributedGet          | 187,399.8 ns |  9,875.07 ns |  6,531.75 ns | 0.9766 |    7180 B |
| CacheFileBenchmarks     | DistributedGet          |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedGet          |  74,651.5 ns |    588.75 ns |    307.93 ns | 0.1221 |    1504 B |
| CacheArrayBenchmarks    | DistributedPut          |     189.4 ns |      0.32 ns |      0.17 ns | 0.0560 |     352 B |
| CacheDatabaseBenchmarks | DistributedPut          | 167,333.5 ns |  3,618.25 ns |  2,393.25 ns | 0.9766 |    6321 B |
| CacheFileBenchmarks     | DistributedPut          |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedPut          |  76,829.9 ns |    747.08 ns |    494.15 ns | 0.2441 |    1581 B |
| CacheArrayBenchmarks    | DistributedRememberMiss |     284.0 ns |      1.53 ns |      1.01 ns | 0.1044 |     656 B |
| CacheDatabaseBenchmarks | DistributedRememberMiss | 535,400.5 ns | 57,098.49 ns | 33,978.40 ns | 1.9531 |   15394 B |
| CacheFileBenchmarks     | DistributedRememberMiss |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedRememberMiss | 212,905.2 ns |  7,570.54 ns |  5,007.44 ns | 0.4883 |    3049 B |
| CacheArrayBenchmarks    | HybridGet               |     544.4 ns |      1.73 ns |      1.15 ns | 0.0687 |     432 B |
| CacheDatabaseBenchmarks | HybridGet               |     549.4 ns |      0.99 ns |      0.65 ns | 0.0687 |     432 B |
| CacheFileBenchmarks     | HybridGet               |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridGet               |     558.0 ns |      1.59 ns |      0.95 ns | 0.0687 |     432 B |
| CacheArrayBenchmarks    | HybridPut               |   1,042.8 ns |     60.94 ns |     40.31 ns | 0.1659 |    1048 B |
| CacheDatabaseBenchmarks | HybridPut               | 173,984.3 ns |  2,825.44 ns |  1,868.85 ns | 1.2207 |    7680 B |
| CacheFileBenchmarks     | HybridPut               |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridPut               |  80,201.6 ns |    407.78 ns |    269.72 ns | 0.3662 |    2753 B |
| CacheArrayBenchmarks    | HybridRememberMiss      |   2,006.4 ns |     45.65 ns |     30.19 ns | 0.2213 |    1400 B |
| CacheDatabaseBenchmarks | HybridRememberMiss      | 338,747.8 ns |  5,506.96 ns |  2,880.25 ns | 1.9531 |   14229 B |
| CacheFileBenchmarks     | HybridRememberMiss      |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridRememberMiss      | 162,786.1 ns |  1,025.14 ns |    610.04 ns | 0.7324 |    4776 B |
| CacheArrayBenchmarks    | HybridL2Get             |     840.7 ns |      2.99 ns |      1.98 ns | 0.1421 |     896 B |
| CacheDatabaseBenchmarks | HybridL2Get             | 191,494.6 ns |  2,254.44 ns |  1,491.17 ns | 0.9766 |    7978 B |
| CacheFileBenchmarks     | HybridL2Get             |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2Get             |  77,441.6 ns |    771.45 ns |    459.08 ns | 0.2441 |    2264 B |
| CacheArrayBenchmarks    | HybridL2Put             |     272.2 ns |      1.11 ns |      0.66 ns | 0.1144 |     720 B |
| CacheDatabaseBenchmarks | HybridL2Put             | 173,691.6 ns |  2,113.34 ns |  1,257.61 ns | 0.9766 |    7353 B |
| CacheFileBenchmarks     | HybridL2Put             |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2Put             |  77,893.6 ns |  1,270.74 ns |    664.62 ns | 0.3662 |    2424 B |
| CacheArrayBenchmarks    | HybridL2RememberMiss    |     925.5 ns |      1.42 ns |      0.85 ns | 0.1650 |    1040 B |
| CacheDatabaseBenchmarks | HybridL2RememberMiss    | 339,923.8 ns |  6,562.55 ns |  3,905.27 ns | 1.9531 |   13957 B |
| CacheFileBenchmarks     | HybridL2RememberMiss    |           NA |           NA |           NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2RememberMiss    | 159,935.5 ns |    911.08 ns |    602.62 ns | 0.4883 |    4416 B |

Benchmarks with issues:
  CacheFileBenchmarks.DistributedGet: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.DistributedPut: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.DistributedRememberMiss: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridGet: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridPut: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridRememberMiss: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2Get: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2Put: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2RememberMiss: Job-PXRVUU(IterationCount=10, LaunchCount=1, WarmupCount=3)
