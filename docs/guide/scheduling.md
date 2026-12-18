# Task scheduling

LaraNet's scheduler is Laravel 12's: define the schedule in code, run `schedule:run` from cron once a minute (or keep `schedule:work` running), and each due task runs. Cron expressions, frequency helpers, time zones and next run dates match Laravel's (`dragonmantank/cron-expression`), checked against a recorded corpus. The [console parity table](../parity/console.md#the-scheduler) compares it method by method; the [M22 decision record](../decisions/2026-12-17-m22-console.md) explains the differences.

## Defining the schedule

```csharp
Application.Configure()
    .WithSchedule(schedule =>
    {
        // An Artisan command (by command line, or by class with Command<SendEmails>()).
        schedule.Command("emails:send", [new("0", "Taylor"), new("--force", true)]).DailyAt("13:00");

        // A queued job (dispatched to its queue), or a job that is not IShouldQueue (run now).
        schedule.Job(sp => new ProcessPodcast()).EveryFiveMinutes();
        schedule.Job(sp => new ProcessPodcast(), queue: "podcasts", connection: "redis").Hourly();

        // A closure; returning false (or throwing) counts as a failure.
        schedule.Call(async (sp, ct) =>
        {
            await sp.GetRequiredService<InvoiceService>().CloseDayAsync(ct);
            return null;
        }).Daily().Name("close-day");

        // A shell command, through /bin/sh.
        schedule.Exec("node /srv/scripts/report.js").Weekdays().At("17:00");
    });
```

Parameters given by name compile as Laravel compiles them: `[new("--force", true)]` becomes `--force='1'`, `[new("0", "Taylor")]` a quoted positional `'Taylor'`, and `[new("user", "Taylor")]` becomes `user='Taylor'`, which is not how arguments are passed, exactly as in Laravel. The command line is then split with the shell's quoting, as `sh` splits Laravel's, so `schedule.Command("greet 'Taylor Otwell'")` passes one argument, `Taylor Otwell`.

`Exec` runs through `/bin/sh` with standard input closed, so a command that reads it gets end of file instead of blocking the scheduler. `AsUser("deploy")` runs it with `sudo -n -u deploy -- sh -c`: the scheduler's user needs a sudo rule that asks no password, and without one the task fails at once instead of waiting for a prompt. The output file is written by the scheduler's user, not by `deploy` (in Laravel the redirect runs inside `sudo`, so `deploy` owns it).

## Frequencies

`Cron("* * * * *")` and every Laravel helper, in PascalCase: `EverySecond`, `EveryTwoSeconds`, `EveryFiveSeconds`, `EveryTenSeconds`, `EveryFifteenSeconds`, `EveryTwentySeconds`, `EveryThirtySeconds`, `EveryMinute`, `EveryTwoMinutes` … `EveryThirtyMinutes`, `Hourly`, `HourlyAt(17)`, `EveryOddHour`, `EveryTwoHours` … `EverySixHours`, `Daily`, `At("13:00")`, `DailyAt("13:00")`, `TwiceDaily(1, 13)`, `TwiceDailyAt(1, 13, 15)`, `Weekly`, `WeeklyOn(1, "8:00")`, `Monthly`, `MonthlyOn(4, "15:00")`, `TwiceMonthly(1, 16, "13:00")`, `LastDayOfMonth("15:00")`, `Quarterly`, `QuarterlyOn(4, "14:00")`, `Yearly`, `YearlyOn(6, 1, "17:00")`, and the day constraints `Weekdays`, `Weekends`, `Mondays` … `Sundays` and `Days(Schedule.Monday, Schedule.Wednesday)`. Helpers chain as in Laravel: `Weekly().Mondays().At("13:00")`. A helper only sets the fields it names, so `Daily().Hourly()` stays `0 0 * * *`.

Cron expressions support `L`, `W`, `#`, lists, ranges, steps and the `@daily`-style nicknames. Sub-minute tasks (`EverySecond` … `EveryThirtySeconds`) repeat inside the `schedule:run` that started them until the minute ends; `schedule:interrupt` stops them.

## Time zones

Tasks run in `app.schedule_timezone`, else `app.timezone`, else UTC; a task can set its own with `InTimezone("America/New_York")`. Daylight saving time behaves as in Laravel: a wall time that does not exist (a spring-forward gap) and one that occurs twice (fall back) resolve as PHP resolves them. `schedule:list --timezone=Europe/London` shows the expressions shifted to another zone.

## Constraints

```csharp
schedule.Command("reports:build").Hourly()
    .Environments("production", "staging")
    .Between("8:00", "17:00")          // UnlessBetween for the opposite; overnight ranges work
    .When(() => featureFlags.Reports)  // also When(bool) and an async When((sp, ct) => ...)
    .Skip(() => holidays.IsToday());
```

Tasks do not run while the application is in maintenance mode, unless they call `EvenInMaintenanceMode()`.

## Overlaps and several servers

```csharp
schedule.Command("invoices:sync").EveryMinute().WithoutOverlapping();      // lock expires after 24 hours (WithoutOverlapping(10) for 10 minutes)
schedule.Command("reports:send").Daily().OnOneServer();                    // one server runs it each time it is due
```

Both use M13's cache locks on the default cache store (`schedule.UseCache("redis")` picks another). `OnOneServer` needs a store every server shares, such as Redis or the database store; it was tested with two scheduler processes on shared Redis and PostgreSQL. Combined with `WithoutOverlapping`, a run can be skipped rather than delayed: if another server is still running the previous minute's task, the server that wins this minute skips it because the task overlaps, as in Laravel. The overlap lock is released when the task finishes, fails or is cancelled. A run skipped because the lock is held has no `ExitCode`. `schedule:clear-cache` deletes stale overlap locks.

## Background tasks

`RunInBackground()` lets `schedule:run` start the next task without waiting for this one. LaraNet runs scheduled commands in the same process, so a background task runs on its own .NET task, and `schedule:run` waits for all of them before it exits. The task's `ExitCode` is null until it finishes. Closures cannot run in the background, as in Laravel.

## Hooks and output

```csharp
schedule.Command("emails:send").Daily()
    .SendOutputTo("storage/logs/emails.log")       // AppendOutputTo to append; StoreOutput for a file under storage/logs
    .Before(() => logger.LogInformation("starting"))
    .After(() => logger.LogInformation("done"))     // also Then
    .OnSuccess(() => ...)
    .OnFailureWithOutput(output => alerts.Send(output))
    .PingBefore("https://health.example.com/start")
    .ThenPing("https://health.example.com/done")
    .PingOnFailureIf(isProduction, "https://health.example.com/fail");
```

Pings are GET requests through the `HttpClient` registered in DI, or a new one. A failure is a non-zero exit code, a closure that returns `false`, or an exception. An `OperationCanceledException` that the task throws on its own (an `HttpClient` timeout, say) fails that task, and the run goes on to the next one; only stopping the scheduler cancels the run. When it is stopped, a shell task's processes are killed. The scheduler dispatches `ScheduledTaskStarting`, `ScheduledTaskFinished`, `ScheduledTaskFailed` and `ScheduledTaskSkipped` through the event dispatcher.

## Running the scheduler

```cron
* * * * * cd /srv/billing && dotnet Billing.dll schedule:run >> /dev/null 2>&1
```

| Command | What it does |
|---|---|
| `schedule:run` | Runs the tasks due this minute (`--whisper` hides "No scheduled commands are ready to run.") |
| `schedule:work` | Stays running and starts `schedule:run` at the start of every minute, in the same process (`--run-output-file`) |
| `schedule:list` | Lists the tasks with their next run (`--next`, `--timezone`, `--json`, `-v` for descriptions and full commands) |
| `schedule:test` | Runs one task now (`--name=emails:send`, or pick from a list) |
| `schedule:interrupt` | Stops sub-minute repeats in the current minute |
| `schedule:clear-cache` | Deletes the overlap locks |

Each task line shows **DONE** or **FAIL**. Laravel shows DONE even for a command that failed; LaraNet shows what happened.

## Differences from Laravel

- Scheduled commands run in-process instead of as `php artisan` child processes; a command that calls `Environment.Exit` ends the scheduler too.
- `emailOutputTo`, `emailWrittenOutputTo` and `emailOutputOnFailure` are not available yet; use `OnFailureWithOutput` to send the output yourself.
- `schedule:list` shows `artisan` as the command prefix where Laravel shows `php artisan`.
