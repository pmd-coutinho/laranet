# Native AOT · Can a LaraNet application publish as a native binary?

14 December 2026 · Base `3e08b45`, packages repacked from that commit with `scripts/pack-local.sh` (0.4.0-local). No framework code changed.

**Status: supported with caveats.** A Native AOT publish of the issue tracker sample builds with zero trim or AOT warnings. It passes all 68 contract checks in each of 5 runs. It starts in 16 ms against 277 ms for the trimmed self-contained publish of the same sample. It uses 20.3 MiB of resident memory against 41.2 MiB, and it is one 9.2 MiB file against 29.4 MiB in 75 files. LaraNet Core needed no fixes. There are three caveats. Applications that use LaraNet.Data inherit EF Core's limits: the publishing API's AOT binary fails on its first database request until it has a compiled model. The binary is tied to the C library of the machine that linked it. Only one application has been tested end to end. See [Decision](#decision).

## Question and criteria

[M6](2026-12-14-m6-second-application.md#trimming-and-native-aot) made a trimmed self-contained publish of the issue tracker pass its HTTP contract. Native AOT was left untested because the machine had no native toolchain. To support Native AOT:

- The sample must publish with `-p:PublishAot=true` and no IL2xxx/IL3xxx warning that points into LaraNet.
- The native binary must pass [`contract_check.py`](../../samples/contract_check.py) without changes to the sample's HTTP behavior.
- Each warning or failure that points into LaraNet Core, LaraNet.Data or the generator gets a small fix and a test. Warnings in third-party code are reported, not fixed.

## Environment

- Intel Core i9-14900HX, 32 logical CPUs, 31 GiB, NixOS 27.05 x86_64, kernel 7.3.7-zen1.
- .NET SDK 10.0.404, host 10.0.15, Release, `linux-x64`. Server GC is on in both publishes: the `buildTransitive` props set it, and `/_diagnostics/gc` reported `isServerGC: true` from each binary.
- The machine has no clang, gcc or lld installed. The toolchain came from a temporary Nix shell, which changes no system configuration: clang 21.1.8 (Nix wrapper, which also provides `objcopy`), lld 21.1.8 and zlib. ILCompiler 10.0 needed nothing else, so `zlib` is probably not needed.

```sh
nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib --command <publish command>
```

## Commands

From `LaraNet.PoC`, with `$OUT` any scratch folder:

```sh
scripts/pack-local.sh
rm -rf samples/IssueTracker.LaraNet/{bin,obj} samples/IssueTracker.Domain/{bin,obj}

# Native AOT
nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib --command \
  dotnet publish samples/IssueTracker.LaraNet -c Release -r linux-x64 -p:PublishAot=true -o $OUT/aot

# Same publish with one warning per call site instead of one per assembly (identical binary)
nix shell nixpkgs#clang nixpkgs#lld nixpkgs#zlib --command \
  dotnet publish samples/IssueTracker.LaraNet -c Release -r linux-x64 -p:PublishAot=true -p:TrimmerSingleWarn=false -o $OUT/aot2

# Comparison: trimmed self-contained, as in M6 (no native toolchain needed)
dotnet publish samples/IssueTracker.LaraNet -c Release -r linux-x64 --self-contained -p:PublishTrimmed=true -o $OUT/trimmed

# Contract, startup and RSS, 5 runs each
python3 docs/evidence/native-aot/measure.py aot     $OUT/aot/IssueTracker.LaraNet     samples/contract_check.py 5
python3 docs/evidence/native-aot/measure.py trimmed $OUT/trimmed/IssueTracker.LaraNet samples/contract_check.py 5
```

The first AOT publish took 20 s of wall time. That includes downloading the toolchain (104 MiB from the Nix cache) and the ILCompiler package.

## Warnings

**Issue tracker sample: none.** The compile, the trim analysis and ILC produced no IL2xxx or IL3xxx warnings ([log](../evidence/native-aot/sample-aot-publish.log)). The run with `TrimmerSingleWarn=false` reports every call site, including those inside packages. It also reported none ([log](../evidence/native-aot/sample-aot-publish-singlewarn-off.log)) and produced a byte-identical binary. The trimmed publish also had no warnings ([log](../evidence/native-aot/sample-trimmed-publish.log)).

Building LaraNet Core with the single-file analyzer also on, which is the one analyzer `IsAotCompatible` adds to Core's current settings, gave no warnings. Building LaraNet.Data with the trim, AOT and single-file analyzers on also gave none.

## Contract result

68 of 68 checks passed, with exit code 0, in each of the 5 measured runs of the native binary, and once more in a manual run ([output](../evidence/native-aot/sample-aot-contract.txt)). The trimmed publish also passed 68 of 68 in all 5 runs. There were no failures to report.

## Fixes

None. No warning or failure pointed into LaraNet Core, LaraNet.Data or the generator. The M6 work already did what Native AOT needs: generated dispatchers instead of reflection, `[DynamicallyAccessedMembers]` on the generic registration methods, `RequiresUnreferencedCode`/`RequiresDynamicCode` on the reflection JSON overloads, and a sample that passes `AppJsonContext` metadata. The Release suite passes 280 of 280, the same as at the base commit.

## Measurements

Same sample, same packages, same machine. Both publishes are Release `linux-x64` builds with Server GC. Startup is the time from process spawn to the first `200` from `/health`, polled every 2 ms. RSS is `VmRSS` read right after a full contract run. Each value is the median of 5 runs. Other work on this machine may have added noise. These numbers compare the two publishes. They are not a throughput benchmark.

| Measure | Native AOT | Trimmed self-contained |
|---|---:|---:|
| Startup to first `/health` 200, median (runs) | **16 ms** (10, 17, 16, 20, 16) | 277 ms (390, 253, 285, 277, 249) |
| RSS after contract run, median (range) | **20.3 MiB** (20.2–20.4) | 41.2 MiB (41.0–41.3) |
| Deployed size | **9,608,192 B (9.2 MiB), 1 file** | 30,778,313 B (29.4 MiB), 75 files, not counting 2 `.pdb` |
| Debug symbols, not needed to run | `IssueTracker.LaraNet.dbg`, 19.1 MB | `.pdb`, 59 KB |
| Contract | 68/68 × 5 | 68/68 × 5 |

Throughput and P99 under load were not measured. A benchmark is planned for this machine. Native AOT has no tiered JIT or dynamic PGO, so steady-state throughput can be lower than JIT even though startup is faster. Run the issue tracker suite before claiming any throughput result.

## Publishing API (`src/PoC.App`): what blocks it

`-p:PublishAot=true` on the command line does not work for this project. It reaches the `netstandard2.0` generator project through the project reference, and the SDK stops with `NETSDK1207`. A props file passed with `-p:CustomBeforeMicrosoftCommonProps=…` turns on AOT for `PoC.App` alone: [`pocapp-aot.props`](../evidence/native-aot/pocapp-aot.props). With it, the publish completes and produces a 37 MB binary (118 MB `.dbg`). It reports 788 trim/AOT warnings ([full list](../evidence/native-aot/pocapp-aot-warnings.txt)). None comes from LaraNet Core, LaraNet.Data, PoC.App or the generated code:

| Source | Warnings |
|---|---:|
| EF Core (`Microsoft.EntityFrameworkCore.*`, `System.Reflection` and `SharedTypeExtensions` helpers inside it, its DI extensions) | 720 |
| Npgsql EF Core provider | 60 |
| `PoC.Data` (application code calling EF Core) | 8 |

By code: IL3050 (293), IL2072 (126), IL2060 (96), IL2026 (81), IL2067 (51), with the rest under 25 each. The application's own warnings are `DbContext(DbContextOptions)` (IL2026/IL3050, "EF Core isn't fully compatible with NativeAOT"), `MigrateAsync` (IL3050, "Migrations operations are not supported with NativeAOT"), and `Expression.New` in the `OnModelCreating` value converters (IL2026, five places).

A smoke run on spare ports with no connection string serves `/health` and the in-memory user routes correctly. With a connection string, even one that points at a closed port, the first request that touches EF Core fails before any connection attempt ([log](../evidence/native-aot/pocapp-aot-model-building.log)):

```
System.InvalidOperationException: Model building is not supported when publishing with NativeAOT. Use a compiled model.
```

The kernel returned its usual 500. The connection then closed before the final chunk, so the client saw a truncated body. The JIT build of the same request, which fails on the refused connection, ended the chunked body cleanly. The cause is probably the pooled `DbContext` failing again when the request scope is disposed, which happens after the response is written. Kestrel then aborts the connection, and raw Kestrel uses null loggers, so nothing records the second failure. This explanation is not verified. It matters beyond AOT: the kernel does not report an exception thrown while a request scope is disposed.

Blockers for the publishing API, in the order they would be hit. None was fixed here:

1. **No compiled model.** EF Core needs `dotnet ef dbcontext optimize` (with precompiled queries, `--precompile-queries`, for LINQ under AOT) and `UseModel(...)`. EF Core marks its Native AOT support as experimental.
2. **Migrations in the binary.** `--migrate` calls `MigrateAsync`, which EF Core does not support under AOT. Use a migration bundle or SQL scripts instead.
3. **Value converters built with `Expression.New`** in `OnModelCreating`. They may need rewriting once a compiled model exists.
4. **Untested after those:** Npgsql's 60 warnings, dynamic LINQ in `QueryScopes`/`Pagination` without precompiled queries, and the `--aspnet-host` adapter.

The shared PostgreSQL on this machine was not used, so no data path ran.

## Decision

**Supported with caveats.** LaraNet Core applications that follow the README can publish with Native AOT: generated dispatch, explicit binders, and JSON through `JsonTypeInfo`/source-generated contexts. The issue tracker shows this with no warnings and a full contract pass. It starts about 17× faster, uses half the memory and ships a third of the bytes of the trimmed publish.

Caveats:

- **LaraNet.Data does not make EF Core AOT-ready.** LaraNet.Data's own code is clean under the analyzers. Its EF Core dependency is not, and an application needs a compiled model and must keep migrations out of the AOT binary. Until the publishing API runs with a compiled model, Native AOT applies only to applications without EF Core.
- **The binary depends on the C library of the machine that linked it.** On NixOS, both the AOT binary and the SDK's apphost use `/nix/store/…-glibc-2.44/lib/ld-linux-x86-64.so.2` as their ELF interpreter, and the AOT binary has a matching `RUNPATH`. It will not start on a mainstream distribution without `patchelf`. Link on the deployment distribution or a container image of it. This holds for any glibc AOT binary: the target needs a glibc at least as new as the build machine's.
- **Native toolchain at publish time.** Publishing needs clang (or gcc) and `objcopy`. The SDK still builds and tests without them.
- **Not yet tested:** the Minimal API twin, the template project, throughput under load, `linux-arm64`, macOS and Windows.

Next:

1. Build the publishing API with an EF Core compiled model and precompiled queries, then publish it with AOT and run it against a throwaway schema.
2. Have the kernel report exceptions thrown while a request scope is disposed.
3. Consider replacing Core's three analyzer flags with `IsAotCompatible`. It sets the same flags plus the single-file analyzer, which is already clean.
4. Add an AOT publish of the issue tracker to the checks run for each package change, on a machine with a native toolchain.

## Evidence

All under [`docs/evidence/native-aot/`](../evidence/native-aot/). Absolute paths are shortened.

- `sample-aot-publish.log`, `sample-aot-publish-singlewarn-off.log`, `sample-trimmed-publish.log`: publish output.
- `sample-aot-contract.txt`: contract output against the native binary.
- `measure.py`: the startup, contract and RSS script.
- `pocapp-aot.props`, `pocapp-aot-warnings.txt`, `pocapp-aot-model-building.log`: publishing API trial.
