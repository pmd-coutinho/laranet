```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  Job-SUKTIG : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

IterationCount=10  LaunchCount=1  WarmupCount=3  

```
| Type                    | Method                  | Mean            | Error         | StdDev        | Gen0   | Allocated |
|------------------------ |------------------------ |----------------:|--------------:|--------------:|-------:|----------:|
| CacheArrayBenchmarks    | LaraNetGet              |        314.0 ns |       2.16 ns |       1.43 ns | 0.0157 |     304 B |
| CacheDatabaseBenchmarks | LaraNetGet              |     43,763.7 ns |   2,218.09 ns |   1,467.13 ns | 0.1831 |    3734 B |
| CacheFileBenchmarks     | LaraNetGet              |      4,208.6 ns |      61.43 ns |      40.63 ns | 0.1068 |    2048 B |
| CacheRedisBenchmarks    | LaraNetGet              |     47,679.1 ns |     495.37 ns |     327.66 ns | 0.0610 |    1152 B |
| CacheArrayBenchmarks    | LaraNetPut              |        216.9 ns |       1.27 ns |       0.75 ns | 0.0079 |     152 B |
| CacheDatabaseBenchmarks | LaraNetPut              |  6,031,659.5 ns | 391,159.01 ns | 258,727.46 ns |      - |    3945 B |
| CacheFileBenchmarks     | LaraNetPut              |     29,854.0 ns |     352.24 ns |     209.61 ns | 0.3052 |    6560 B |
| CacheRedisBenchmarks    | LaraNetPut              |     49,205.0 ns |     683.65 ns |     452.19 ns |      - |     776 B |
| CacheArrayBenchmarks    | LaraNetRememberHit      |        332.2 ns |       1.38 ns |       0.91 ns | 0.0157 |     304 B |
| CacheDatabaseBenchmarks | LaraNetRememberHit      |     44,347.4 ns |   1,898.97 ns |   1,130.05 ns | 0.1221 |    3856 B |
| CacheFileBenchmarks     | LaraNetRememberHit      |      4,171.8 ns |      52.11 ns |      34.47 ns | 0.1068 |    2136 B |
| CacheRedisBenchmarks    | LaraNetRememberHit      |     47,470.5 ns |     470.52 ns |     280.00 ns | 0.0610 |    1240 B |
| CacheArrayBenchmarks    | LaraNetRememberMiss     |        557.2 ns |       7.40 ns |       4.90 ns | 0.0286 |     544 B |
| CacheDatabaseBenchmarks | LaraNetRememberMiss     | 12,670,055.2 ns | 696,711.00 ns | 460,831.19 ns |      - |   10754 B |
| CacheFileBenchmarks     | LaraNetRememberMiss     |     39,668.3 ns |     393.73 ns |     260.43 ns | 0.5493 |   10968 B |
| CacheRedisBenchmarks    | LaraNetRememberMiss     |    138,301.5 ns |   3,038.47 ns |   2,009.76 ns |      - |    3073 B |
| CacheArrayBenchmarks    | DistributedGet          |        292.7 ns |       1.82 ns |       1.09 ns | 0.0267 |     504 B |
| CacheDatabaseBenchmarks | DistributedGet          |    101,862.2 ns |   4,402.82 ns |   2,912.19 ns | 0.2441 |    7183 B |
| CacheFileBenchmarks     | DistributedGet          |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedGet          |     49,368.5 ns |     942.17 ns |     623.19 ns | 0.0610 |    1504 B |
| CacheArrayBenchmarks    | DistributedPut          |        152.9 ns |       0.93 ns |       0.62 ns | 0.0186 |     352 B |
| CacheDatabaseBenchmarks | DistributedPut          |  6,372,268.8 ns | 279,465.54 ns | 184,849.15 ns |      - |    6320 B |
| CacheFileBenchmarks     | DistributedPut          |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedPut          |     54,163.2 ns |     654.12 ns |     389.26 ns | 0.0610 |    1584 B |
| CacheArrayBenchmarks    | DistributedRememberMiss |        249.2 ns |       1.64 ns |       1.09 ns | 0.0348 |     656 B |
| CacheDatabaseBenchmarks | DistributedRememberMiss | 13,373,185.4 ns | 999,966.26 ns | 661,415.77 ns |      - |   15305 B |
| CacheFileBenchmarks     | DistributedRememberMiss |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | DistributedRememberMiss |    145,208.6 ns |   2,463.85 ns |   1,629.68 ns |      - |    3048 B |
| CacheArrayBenchmarks    | HybridGet               |        516.5 ns |       2.67 ns |       1.77 ns | 0.0229 |     432 B |
| CacheDatabaseBenchmarks | HybridGet               |        496.2 ns |       2.48 ns |       1.48 ns | 0.0229 |     432 B |
| CacheFileBenchmarks     | HybridGet               |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridGet               |        506.5 ns |       1.92 ns |       1.14 ns | 0.0229 |     432 B |
| CacheArrayBenchmarks    | HybridPut               |        665.9 ns |      13.00 ns |       6.80 ns | 0.0553 |    1048 B |
| CacheDatabaseBenchmarks | HybridPut               |  6,023,388.2 ns | 309,620.68 ns | 204,794.91 ns |      - |    7652 B |
| CacheFileBenchmarks     | HybridPut               |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridPut               |     56,706.7 ns |     706.19 ns |     467.10 ns | 0.1221 |    2752 B |
| CacheArrayBenchmarks    | HybridRememberMiss      |      1,485.4 ns |      31.46 ns |      20.81 ns | 0.0744 |    1400 B |
| CacheDatabaseBenchmarks | HybridRememberMiss      |  5,779,480.8 ns | 248,308.04 ns | 164,240.40 ns |      - |   16110 B |
| CacheFileBenchmarks     | HybridRememberMiss      |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridRememberMiss      |    122,904.4 ns |   2,635.08 ns |   1,742.94 ns | 0.2441 |    4768 B |
| CacheArrayBenchmarks    | HybridL2Get             |        805.6 ns |       8.96 ns |       5.92 ns | 0.0467 |     896 B |
| CacheDatabaseBenchmarks | HybridL2Get             |    116,853.9 ns |   8,804.99 ns |   5,823.96 ns | 0.2441 |    7957 B |
| CacheFileBenchmarks     | HybridL2Get             |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2Get             |     51,262.1 ns |   1,938.64 ns |   1,153.65 ns |      - |    2264 B |
| CacheArrayBenchmarks    | HybridL2Put             |        197.7 ns |       1.53 ns |       1.01 ns | 0.0381 |     720 B |
| CacheDatabaseBenchmarks | HybridL2Put             |  6,324,330.6 ns | 469,383.20 ns | 310,467.93 ns |      - |    7296 B |
| CacheFileBenchmarks     | HybridL2Put             |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2Put             |     56,616.6 ns |   1,214.04 ns |     803.01 ns | 0.1221 |    2424 B |
| CacheArrayBenchmarks    | HybridL2RememberMiss    |        890.5 ns |       7.23 ns |       4.78 ns | 0.0544 |    1040 B |
| CacheDatabaseBenchmarks | HybridL2RememberMiss    |  5,966,739.4 ns | 196,402.79 ns | 102,722.46 ns |      - |   15846 B |
| CacheFileBenchmarks     | HybridL2RememberMiss    |              NA |            NA |            NA |     NA |        NA |
| CacheRedisBenchmarks    | HybridL2RememberMiss    |    120,921.0 ns |   1,832.46 ns |   1,212.06 ns |      - |    4408 B |

Benchmarks with issues:
  CacheFileBenchmarks.DistributedGet: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.DistributedPut: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.DistributedRememberMiss: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridGet: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridPut: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridRememberMiss: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2Get: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2Put: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
  CacheFileBenchmarks.HybridL2RememberMiss: Job-SUKTIG(IterationCount=10, LaunchCount=1, WarmupCount=3)
