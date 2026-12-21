```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1
WarmupCount=3

```
| Method                       | Mean      | Error     | StdDev    | Gen0   | Allocated |
|----------------------------- |----------:|----------:|----------:|-------:|----------:|
| HandWritten_Slug             | 63.485 ns | 0.3384 ns | 0.2238 ns | 0.0131 |     248 B |
| Str_Slug                     | 57.386 ns | 0.5596 ns | 0.3330 ns | 0.0050 |      96 B |
| Str_Slug_Unchanged           | 11.231 ns | 0.2196 ns | 0.1453 ns |      - |         - |
| HandWritten_Snake            | 58.456 ns | 1.1074 ns | 0.7324 ns | 0.0123 |     232 B |
| Str_Snake                    |  5.766 ns | 0.0190 ns | 0.0125 ns |      - |         - |
| HandWritten_Camel            | 49.069 ns | 0.2219 ns | 0.1468 ns | 0.0114 |     216 B |
| Str_Camel                    |  6.145 ns | 0.0252 ns | 0.0167 ns |      - |         - |
| HandWritten_Studly           | 38.305 ns | 0.1901 ns | 0.1131 ns | 0.0093 |     176 B |
| Str_Studly                   |  4.487 ns | 0.0494 ns | 0.0327 ns |      - |         - |
| HandWritten_Limit            | 10.353 ns | 0.0720 ns | 0.0476 ns | 0.0068 |     128 B |
| Str_Limit                    | 10.444 ns | 0.0743 ns | 0.0442 ns | 0.0068 |     128 B |
| HandWritten_Between          | 10.502 ns | 0.0544 ns | 0.0360 ns | 0.0030 |      56 B |
| Str_Between                  | 19.567 ns | 0.1797 ns | 0.1188 ns | 0.0072 |     136 B |
| HandWritten_ContainsAny      | 26.205 ns | 0.3485 ns | 0.2305 ns |      - |         - |
| Str_ContainsAny              | 25.349 ns | 0.0878 ns | 0.0581 ns |      - |         - |
| HandWritten_IsWildcard_Regex | 17.631 ns | 0.0877 ns | 0.0580 ns |      - |         - |
| Str_IsWildcard               |  8.526 ns | 0.0725 ns | 0.0480 ns |      - |         - |
