using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Scheduling;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22 review: the APIs and behaviour the fixes added (opt-in .env, the maintenance opt-out, sudo -n, ...).</summary>
public sealed class ReviewAdditionsM22Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-additions-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ApplicationBuilder Builder(params (string Key, string Value)[] environment) => Application.Configure().WithBasePath(_root)
        .WithEnvironmentStore(new InMemoryEnvironmentStore(environment.Select(static e => KeyValuePair.Create(e.Key, e.Value))))
        .WithRoutes(static routes => routes.Map(static r => r.Get("/", static (_, _) => ValueTask.FromResult(Response.Html("home")))));

    // ----- M1 -----

    [Fact]
    public async Task Only_the_commands_that_inspect_a_broken_application_run_despite_failed_checks()
    {
        await using var app = Builder(("APP_ENV", "production")).WithServices(static s => s.AddAppKey()).Build(["route:list"]);
        Assert.NotEmpty(app.ValidationErrors);
        foreach (var args in new[] { ["list"], ["help", "schedule:run"], ["route:list", "-vv"], ["about"], ["env"], ["key:generate", "--show"], ["config:clear"], ["down"], ["up"], ["make:controller", "X"], ["stub:publish"], ["schedule:run", "--help"], new[] { "no:such-command" } })
            Assert.True(app.RunsDespiteFailedChecks(args), string.Join(' ', args));
        foreach (var args in new[] { ["schedule:run"], ["sched:run"], ["schedule:work"], ["queue:work"], ["queue:clear"], ["config:cache"], new[] { "cache:clear" } })
            Assert.False(app.RunsDespiteFailedChecks(args), string.Join(' ', args));
        Assert.Equal(1, await app.RunConsoleAsync(["queue:work", "--once"]));
    }

    // ----- M5 -----

    [Fact]
    public async Task The_env_file_loads_when_the_application_asks_for_it()
    {
        File.WriteAllText(Path.Combine(_root, ".env"), "GREETING=\"hello world\"\n");
        var store = new InMemoryEnvironmentStore();
        await using (var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(store).WithEnvironmentFile().Build())
            Assert.Equal("hello world", store.Get("GREETING"));

        // With it on, a file phpdotenv rejects stops the application, as in Laravel.
        File.WriteAllText(Path.Combine(_root, ".env"), "GREETING=hello world\n");
        var error = Assert.Throws<InvalidOperationException>(() => Application.Configure().WithBasePath(_root)
            .WithEnvironmentStore(new InMemoryEnvironmentStore()).WithEnvironmentFile().Build());
        Assert.StartsWith("The environment file is invalid!", error.Message, StringComparison.Ordinal);
    }

    // ----- M6: ConfirmableTrait on key:generate -----

    [Fact]
    public async Task Key_generate_asks_first_in_production()
    {
        var env = Path.Combine(_root, ".env");
        const string original = "# kept\nAPP_ENV=production\nAPP_KEY=base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\nOTHER=1\n";
        File.WriteAllText(env, original);
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(new InMemoryEnvironmentStore()).WithEnvironmentFile().Build([]);
        Assert.True(app.Environment.IsProduction());

        // -n answers no: Laravel's key:generate then returns without writing (exit code 0).
        var output = ConsoleOutput.Buffered(width: 120);
        Assert.Equal(0, await app.Artisan.RunAsync(["key:generate", "-n"], output, new StringReader("")));
        Assert.Contains("Command cancelled.", output.Fetch(), StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllText(env));

        output = ConsoleOutput.Buffered(width: 120);
        Assert.Equal(0, await app.Artisan.RunAsync(["key:generate", "--force"], output, new StringReader("")));
        var written = File.ReadAllText(env);
        Assert.NotEqual(original, written);
        Assert.Contains("# kept\n", written, StringComparison.Ordinal);
        Assert.Contains("OTHER=1\n", written, StringComparison.Ordinal);
    }

    // ----- M4 -----

    [Fact]
    public async Task Without_maintenance_mode_down_says_requests_are_still_served()
    {
        await using var test = TestApplication.Create(Builder(("APP_ENV", "local")).WithoutMaintenanceMode());
        Assert.Equal(0, await test.Application.Artisan.CallAsync("down"));
        Assert.Contains("Requests are still served", test.Application.Artisan.Output(), StringComparison.Ordinal);
        Assert.Equal(200, (await test.GetAsync("/")).StatusCode);
    }

    // ----- m11 -----

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task A_task_run_as_another_user_uses_sudo_without_a_prompt_and_an_empty_stdin()
    {
        if (OperatingSystem.IsWindows())
            return;
        var recorded = Path.Combine(_root, "sudo-args");
        var sudo = Path.Combine(_root, "fake-sudo");
        // Records its arguments, then runs what follows "--", as sudo would.
        File.WriteAllText(sudo, $"#!/bin/sh\nprintf '%s\\n' \"$@\" > '{recorded}'\nwhile [ \"$1\" != \"--\" ]; do shift; done\nshift\nexec \"$@\"\n");
        File.SetUnixFileMode(sudo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var log = Path.Combine(_root, "task.log");
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new ManualTimeProvider(new DateTimeOffset(2025, 1, 15, 9, 30, 0, TimeSpan.Zero)));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(new ApplicationPaths(_root));
        services.AddSingleton(new ConfigRepository());
        ScheduledEvent task = null!;
        services.AddSingleton(sp =>
        {
            var schedule = new Schedule(sp);
            task = schedule.Exec("read line; echo \"stdin [$line]\"").AsUser("deploy").SendOutputTo(log);
            return schedule;
        });
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<Schedule>();
        var previous = ScheduledEvent.SudoExecutable;
        try
        {
            ScheduledEvent.SudoExecutable = sudo;
            await task.RunAsync(provider).WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            ScheduledEvent.SudoExecutable = previous;
        }
        Assert.Equal(["-n", "-u", "deploy", "--", "sh", "-c"], File.ReadAllLines(recorded).Take(6));
        Assert.Equal("stdin []\n", File.ReadAllText(log));
        Assert.Equal(0, task.ExitCode);
    }

    // ----- m1 -----

    [Fact]
    public void Scheduled_command_lines_split_with_the_shells_quoting()
    {
        Assert.Equal(["greet", "it's", "a b", "$HOME", "x\"y", "back\\slash", "--opt=v w"],
            ShellWords.Split("greet 'it'\\''s' \"a b\" '$HOME' \"x\\\"y\" 'back\\slash' --opt='v w'"));
        Assert.Equal(["a", "b"], ShellWords.Split("  a\tb  "));
        Assert.Throws<FormatException>(() => ShellWords.Split("greet 'open"));
    }

    // ----- Artisan's exception filter (the parity row "exception rendering") -----

    [Fact]
    public async Task A_command_that_throws_OperationCanceledException_on_its_own_fails_with_exit_1()
    {
        var artisan = new Artisan(new ServiceCollection().BuildServiceProvider(),
        [
            CommandDescriptor.Parse("fetch", static _ => new ClosureCommand(static _ => throw new TaskCanceledException("The request timed out."))),
        ]);
        var output = ConsoleOutput.Buffered(width: 120);
        Assert.Equal(1, await artisan.RunAsync(["fetch"], output, TextReader.Null));
        Assert.Contains("The request timed out.", output.Fetch(), StringComparison.Ordinal);

        // A cancellation of the run itself still propagates, so Ctrl+C ends the process.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var waiting = new Artisan(new ServiceCollection().BuildServiceProvider(),
        [
            CommandDescriptor.Parse("wait", static _ => new ClosureCommand(static async c =>
            {
                await Task.Delay(Timeout.Infinite, c.CancellationToken);
                return 0;
            })),
        ]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.RunAsync(["wait"], ConsoleOutput.Buffered(), TextReader.Null, cancelled.Token));
    }
}
