```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                       | Mean         | Error     | StdDev    | Gen0   | Allocated |
|----------------------------- |-------------:|----------:|----------:|-------:|----------:|
| HandWritten_Slug             |    64.748 ns | 0.3442 ns | 0.2048 ns | 0.0131 |     248 B |
| Str_Slug                     |   834.309 ns | 4.4335 ns | 2.9325 ns | 0.1307 |    2472 B |
| Str_Slug_Unchanged           |    14.741 ns | 0.2818 ns | 0.1864 ns |      - |         - |
| HandWritten_Snake            |    59.684 ns | 1.4679 ns | 0.9709 ns | 0.0123 |     232 B |
| Str_Snake                    | 1,822.856 ns | 6.4041 ns | 4.2359 ns | 0.2041 |    3864 B |
| HandWritten_Camel            |    49.731 ns | 0.6149 ns | 0.3659 ns | 0.0114 |     216 B |
| Str_Camel                    |   644.048 ns | 3.1262 ns | 1.8604 ns | 0.1316 |    2488 B |
| HandWritten_Studly           |    40.223 ns | 0.2547 ns | 0.1685 ns | 0.0093 |     176 B |
| Str_Studly                   |   479.618 ns | 4.6011 ns | 3.0434 ns | 0.0944 |    1784 B |
| HandWritten_Limit            |    11.051 ns | 0.1022 ns | 0.0676 ns | 0.0068 |     128 B |
| Str_Limit                    |   951.176 ns | 6.4478 ns | 4.2648 ns | 0.1659 |    3136 B |
| HandWritten_Between          |    10.451 ns | 0.0425 ns | 0.0281 ns | 0.0030 |      56 B |
| Str_Between                  |    19.753 ns | 0.2473 ns | 0.1636 ns | 0.0072 |     136 B |
| HandWritten_ContainsAny      |    25.683 ns | 0.0975 ns | 0.0580 ns |      - |         - |
| Str_ContainsAny              |    26.226 ns | 0.0718 ns | 0.0427 ns |      - |         - |
| HandWritten_IsWildcard_Regex |    18.214 ns | 0.3425 ns | 0.2038 ns |      - |         - |
| Str_IsWildcard               |     8.564 ns | 0.0559 ns | 0.0370 ns |      - |         - |
