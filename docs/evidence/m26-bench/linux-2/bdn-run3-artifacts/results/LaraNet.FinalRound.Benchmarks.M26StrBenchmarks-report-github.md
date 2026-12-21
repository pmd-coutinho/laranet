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
| HandWritten_Slug             | 64.716 ns | 0.8016 ns | 0.5302 ns | 0.0131 |     248 B |
| Str_Slug                     | 58.033 ns | 0.5432 ns | 0.3593 ns | 0.0050 |      96 B |
| Str_Slug_Unchanged           | 11.605 ns | 0.1546 ns | 0.1023 ns |      - |         - |
| HandWritten_Snake            | 60.067 ns | 1.0020 ns | 0.6628 ns | 0.0123 |     232 B |
| Str_Snake                    |  5.773 ns | 0.0285 ns | 0.0188 ns |      - |         - |
| HandWritten_Camel            | 49.113 ns | 0.5476 ns | 0.2864 ns | 0.0114 |     216 B |
| Str_Camel                    |  6.205 ns | 0.0185 ns | 0.0097 ns |      - |         - |
| HandWritten_Studly           | 40.018 ns | 0.2543 ns | 0.1682 ns | 0.0093 |     176 B |
| Str_Studly                   |  4.509 ns | 0.0296 ns | 0.0196 ns |      - |         - |
| HandWritten_Limit            | 11.102 ns | 0.1157 ns | 0.0765 ns | 0.0068 |     128 B |
| Str_Limit                    | 10.102 ns | 0.1128 ns | 0.0746 ns | 0.0068 |     128 B |
| HandWritten_Between          | 10.629 ns | 0.0588 ns | 0.0389 ns | 0.0030 |      56 B |
| Str_Between                  | 19.473 ns | 0.0999 ns | 0.0661 ns | 0.0072 |     136 B |
| HandWritten_ContainsAny      | 26.219 ns | 0.1294 ns | 0.0856 ns |      - |         - |
| Str_ContainsAny              | 25.441 ns | 0.0829 ns | 0.0493 ns |      - |         - |
| HandWritten_IsWildcard_Regex | 18.040 ns | 0.1232 ns | 0.0815 ns |      - |         - |
| Str_IsWildcard               |  8.502 ns | 0.0459 ns | 0.0304 ns |      - |         - |
