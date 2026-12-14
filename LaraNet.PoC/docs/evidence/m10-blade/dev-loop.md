# M10 phase 2: developer loop under `dotnet watch`

14 December 2026. These are manual timings, not a load benchmark. Measured on a 32-thread i9-14900HX with .NET SDK 10.0.404, `dotnet watch --non-interactive run` of `src/PoC.App` (Debug, in-memory, no database), and `DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1`. The project was a copy of the worktree in a scratch folder, so the edits never touched the repository.

The home page was given a model (`HomePage(string Tagline)`) with two markers: `template-v0` in the template and `model-v0` in the controller. [`dev-loop-timing.py`](dev-loop-timing.py) makes each edit, then polls `GET /` every 50 ms until the new text appears. Each time is from the file write to the first response with the change.

## Before the fix: hot reload stopped after one template edit

| Edit | Time |
|---|---|
| Startup (build and run) | 6.6 s |
| Template text, 1st edit | 0.52 s |
| Template text, 2nd edit | never applied: `The runtime failed to applying the change: The assembly update failed.` `Further changes won't be applied to this process.` |
| Template text, 3rd edit | never applied |
| C# value in the controller | never applied, although `dotnet watch` printed "C# and Razor changes applied" |

The generator wrote template text as UTF-8 literals (`"..."u8`). Each edited UTF-8 literal adds a data field to the assembly. The runtime applied the first such delta and refused the second. From then on `dotnet watch` reported every change as applied, but the process served the old page until it was restarted by hand.

## After the fix: string literals in Debug builds

In a Debug build the generator now writes the text as string literals, which hot reload applies, and encodes them at run time. Release builds, which are what gets published and benchmarked, keep the UTF-8 literals. `BladeHotReloadM10Tests` checks both forms and that they render the same output.

| Edit | Times (3 runs, or 2 for the last row) | How it was applied |
|---|---|---|
| Startup (build and run) | 5.0 s | |
| Template text (`.blade.html`) | 0.46 s, 0.16 s, 0.11 s | hot reload, no restart |
| C# value in the controller (method body) | 0.11 s, 0.11 s, 0.11 s | hot reload, no restart |
| New property on the view model (`record HomePage(..., int Extra = 10)`) and its use in the template | 8.02 s, 7.51 s | rude edit ("Attempted to invoke a deleted method implementation"), automatic restart |

Without `DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1`, an interactive `dotnet watch` asks before the restart in the last case.

Razor Pages was not timed here. Its documented loop is the same: hot reload for markup and method bodies, and a restart for rude edits. The owner's Razor Pages comparison at the end of the roadmap covers runtime performance, not this loop.
