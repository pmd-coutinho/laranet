# JIT compilations, P4 code, Workstation GC, 900 sockets, 90 s of broadcast

`DOTNET_JitStdOutFile` with `DOTNET_JitDisasmSummary=1`, counted by owning assembly and tier.

| Assembly | Tier | Methods | Code bytes |
|---|---|---:|---:|
| ASP.NET Core | FullOpts | 1 | 8,236 |
| ASP.NET Core | Instrumented Tier0 | 23 | 3,096 |
| ASP.NET Core | Instrumented Tier1 | 192 | 99,952 |
| ASP.NET Core | Tier0 | 30 | 3,917 |
| ASP.NET Core | Tier1 | 45 | 6,044 |
| ASP.NET Core | Tier1 with Dynamic PGO | 38 | 10,030 |
| ASP.NET Core | Tier1 with Synthesized PGO | 74 | 116,510 |
| LaraNet | Instrumented Tier0 | 130 | 103,994 |
| LaraNet | Tier-0 switched to FullOpts | 3 | 4,421 |
| LaraNet | Tier0 | 223 | 57,645 |
| LaraNet | Tier1 | 52 | 7,366 |
| LaraNet | Tier1 with Dynamic PGO | 8 | 1,366 |
| LaraNet | Tier1 with Synthesized PGO | 34 | 69,117 |
| base library | FullOpts | 26 | 4,053 |
| base library | Instrumented Tier0 | 401 | 140,958 |
| base library | Instrumented Tier1 | 810 | 261,963 |
| base library | Tier-0 switched to FullOpts | 1 | 382 |
| base library | Tier0 | 848 | 99,296 |
| base library | Tier1 | 302 | 43,858 |
| base library | Tier1 with Dynamic PGO | 203 | 27,590 |
| base library | Tier1 with Synthesized PGO | 226 | 160,844 |
| generic over LaraNet types | Instrumented Tier0 | 8 | 1,058 |
| generic over LaraNet types | Tier0 | 61 | 6,611 |
| generic over LaraNet types | Tier1 | 6 | 673 |
| generic over LaraNet types | Tier1 with Dynamic PGO | 2 | 684 |
| soak host | Tier0 | 6 | 4,874 |
| **all** | | **3753** | **1,244,538** |
