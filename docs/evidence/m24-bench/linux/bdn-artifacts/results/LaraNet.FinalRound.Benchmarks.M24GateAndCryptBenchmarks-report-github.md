```

BenchmarkDotNet v0.14.0, NixOS 27.05 (Axolotl)
Intel Core i9-14900HX, 1 CPU, 32 logical and 24 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2
  ShortRun : .NET 10.0.15 (10.0.1526.53008), X64 RyuJIT AVX2

Job=ShortRun  IterationCount=10  LaunchCount=1  
WarmupCount=3  

```
| Method                  | Mean          | Error      | StdDev     | Ratio     | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------ |--------------:|-----------:|-----------:|----------:|--------:|-------:|----------:|------------:|
| HandWritten_Ability     |     0.2143 ns |  0.0074 ns |  0.0044 ns |      1.00 |    0.03 |      - |         - |          NA |
| Gate_Inspect_Ability    |    25.7330 ns |  0.0658 ns |  0.0391 ns |    120.14 |    2.34 |      - |         - |          NA |
| Gate_Inspect_Resource   |    40.2006 ns |  0.1545 ns |  0.1022 ns |    187.69 |    3.67 |      - |         - |          NA |
| Crypt_Encrypt_Aes256Cbc | 2,513.8666 ns | 22.5461 ns | 14.9129 ns | 11,736.85 |  236.98 | 0.1488 |    2808 B |          NA |
| Crypt_Decrypt_Aes256Cbc | 3,514.3782 ns | 16.5781 ns |  8.6706 ns | 16,408.09 |  320.74 | 0.1869 |    3584 B |          NA |
| Crypt_Encrypt_Aes256Gcm | 1,559.9273 ns |  9.5286 ns |  5.6703 ns |  7,283.06 |  143.46 | 0.0916 |    1752 B |          NA |
| Crypt_Decrypt_Aes256Gcm | 2,346.3949 ns | 18.7987 ns | 12.4342 ns | 10,954.95 |  219.43 | 0.1297 |    2448 B |          NA |
| Raw_AesGcm_Encrypt      | 1,315.0886 ns |  5.5220 ns |  2.8881 ns |  6,139.95 |  119.84 | 0.0153 |     320 B |          NA |
