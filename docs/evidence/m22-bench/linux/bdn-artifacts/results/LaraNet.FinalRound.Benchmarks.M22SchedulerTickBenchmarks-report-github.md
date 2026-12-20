```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                               | Mean          | Error        | StdDev       | Ratio    | RatioSD | Gen0    | Gen1   | Allocated | Alloc Ratio |
|------------------------------------- |--------------:|-------------:|-------------:|---------:|--------:|--------:|-------:|----------:|------------:|
| HandWritten_100Tasks_NoneDue         |      29.70 ns |     0.365 ns |     0.241 ns |     1.00 |    0.01 |       - |      - |         - |          NA |
| HandWritten_100Tasks_10Due           |      31.90 ns |     0.297 ns |     0.197 ns |     1.07 |    0.01 |       - |      - |         - |          NA |
| DueEvents_10Tasks_NoneDue            |   8,649.08 ns |    23.189 ns |    13.799 ns |   291.21 |    2.31 |  0.5188 |      - |   10032 B |          NA |
| DueEvents_100Tasks_NoneDue           | 128,893.03 ns |   197.647 ns |   117.616 ns | 4,339.74 |   33.94 |  6.8359 |      - |  129000 B |          NA |
| DueEvents_100Tasks_10Due             | 129,648.19 ns |   544.394 ns |   360.083 ns | 4,365.17 |   35.83 |  6.5918 |      - |  126304 B |          NA |
| ScheduleRun_10Tasks_NoneDue          |   9,416.15 ns |    21.429 ns |    12.752 ns |   317.04 |    2.50 |  0.6256 |      - |   12032 B |          NA |
| ScheduleRun_100Tasks_NoneDue         | 129,337.63 ns |   880.153 ns |   582.167 ns | 4,354.71 |   38.65 |  6.8359 |      - |  131000 B |          NA |
| ScheduleRun_100Tasks_10Due_Callbacks | 169,591.98 ns | 1,827.145 ns | 1,208.543 ns | 5,710.05 |   58.93 | 13.6719 | 0.2441 |  261418 B |          NA |
| ScheduleRun_10Tasks_10Due_Commands   |  49,875.32 ns |   161.684 ns |    96.216 ns | 1,679.27 |   13.41 |  7.5073 | 0.1221 |  142368 B |          NA |
