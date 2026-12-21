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
| HandWritten_Slug             | 64.876 ns | 0.4469 ns | 0.2659 ns | 0.0131 |     248 B |
| Str_Slug                     | 58.261 ns | 0.9368 ns | 0.6197 ns | 0.0050 |      96 B |
| Str_Slug_Unchanged           | 11.481 ns | 0.1654 ns | 0.1094 ns |      - |         - |
| HandWritten_Snake            | 59.600 ns | 0.9394 ns | 0.6214 ns | 0.0123 |     232 B |
| Str_Snake                    |  5.813 ns | 0.0359 ns | 0.0237 ns |      - |         - |
| HandWritten_Camel            | 49.165 ns | 0.6000 ns | 0.3968 ns | 0.0114 |     216 B |
| Str_Camel                    |  6.047 ns | 0.0236 ns | 0.0140 ns |      - |         - |
| HandWritten_Studly           | 40.141 ns | 0.2451 ns | 0.1621 ns | 0.0093 |     176 B |
| Str_Studly                   |  4.564 ns | 0.0198 ns | 0.0131 ns |      - |         - |
| HandWritten_Limit            | 10.530 ns | 0.1595 ns | 0.1055 ns | 0.0068 |     128 B |
| Str_Limit                    |  9.881 ns | 0.1052 ns | 0.0696 ns | 0.0068 |     128 B |
| HandWritten_Between          | 10.398 ns | 0.0684 ns | 0.0358 ns | 0.0030 |      56 B |
| Str_Between                  | 19.495 ns | 0.1150 ns | 0.0761 ns | 0.0072 |     136 B |
| HandWritten_ContainsAny      | 26.051 ns | 0.0701 ns | 0.0464 ns |      - |         - |
| Str_ContainsAny              | 25.852 ns | 0.1144 ns | 0.0756 ns |      - |         - |
| HandWritten_IsWildcard_Regex | 17.762 ns | 0.1564 ns | 0.1035 ns |      - |         - |
| Str_IsWildcard               |  8.451 ns | 0.0469 ns | 0.0310 ns |      - |         - |
