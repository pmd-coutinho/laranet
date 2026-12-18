using System.Diagnostics;
using System.Globalization;
using LaraNet.Core.Cache;
using LaraNet.Tests.Cache;
using Npgsql;
using Publishing.Data;
using StackExchange.Redis;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Console;

/// <summary>
/// M22: <c>OnOneServer</c> with two real scheduler processes (tests/hosts/LaraNet.Schedule.RunnerHost) that share a
/// Redis or a PostgreSQL cache. Both run <c>schedule:run</c> for the same five minutes, released together: each minute a
/// one-server task runs exactly once, and a task without it runs on both.
/// </summary>
public sealed class OnOneServerM22Tests(ITestOutputHelper output) : IAsyncLifetime
{
    private const int Minutes = 5;
    private readonly string _prefix = "laranet_m22_" + Guid.NewGuid().ToString("N")[..10] + "_";
    private readonly string _goFile = Path.Combine(Path.GetTempPath(), "laranet-m22-go-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];
    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _db = null!;

    private static string HostDll
    {
        get
        {
            var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}") ? "Debug" : "Release";
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
                directory = directory.Parent;
            return Path.Combine(directory!.FullName, "tests", "hosts", "LaraNet.Schedule.RunnerHost", "bin", configuration, "net10.0", "LaraNet.Schedule.RunnerHost.dll");
        }
    }

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        _db = new NpgsqlDataSourceBuilder(_schema.ConnectionString).Build();
        await using var command = _db.CreateCommand("CREATE TABLE schedule_runs (task text NOT NULL, minute bigint NOT NULL, pid int NOT NULL)");
        await command.ExecuteNonQueryAsync();
        await new DatabaseStore(_db).EnsureTablesAsync();
    }

    public async Task DisposeAsync()
    {
        // Only the processes this test started.
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            process.Dispose();
        }
        File.Delete(_goFile);
        await _db.DisposeAsync();
        await _schema.DisposeAsync();
    }

    private Process Start(string store, long firstMinute, TaskCompletionSource ready)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { HostDll, _schema.ConnectionString, CacheStoreFixture.RedisConfiguration, store, _prefix, Minutes.ToString(CultureInfo.InvariantCulture), firstMinute.ToString(CultureInfo.InvariantCulture), _goFile })
            info.ArgumentList.Add(arg);
        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == "ready")
                ready.TrySetResult();
            else if (e.Data is not null)
                Log($"[{process.Id}] {e.Data}");
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log($"[{process.Id}!] {e.Data}"); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes.Add(process);
        return process;
    }

    private void Log(string line)
    {
        try
        {
            output.WriteLine(line);
        }
        catch (InvalidOperationException)
        {
        }
    }

    [Theory]
    [InlineData("redis")]
    [InlineData("database")]
    public async Task A_one_server_task_runs_once_a_minute_across_two_processes(string store)
    {
        var firstMinute = new DateTimeOffset(2031, 3, 4, 5, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var readyA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Start(store, firstMinute, readyA);
        var b = Start(store, firstMinute, readyB);
        try
        {
            await Task.WhenAll(readyA.Task, readyB.Task).WaitAsync(TimeSpan.FromSeconds(60));
            await File.WriteAllTextAsync(_goFile, "go");
            await Task.WhenAll(a.WaitForExitAsync(), b.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(0, a.ExitCode);
            Assert.Equal(0, b.ExitCode);

            var runs = new List<(string Task, long Minute, int Pid)>();
            await using (var command = _db.CreateCommand("SELECT task, minute, pid FROM schedule_runs"))
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    runs.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2)));
            }
            // One line per minute and task: how many runs, so a failure shows every minute at once.
            static string Summary(IEnumerable<(string Task, long Minute)> rows) => string.Join('\n', rows
                .GroupBy(static r => (r.Minute, r.Task)).OrderBy(static g => g.Key.Minute).ThenBy(static g => g.Key.Task, StringComparer.Ordinal)
                .Select(static g => $"{g.Key.Minute} {g.Key.Task} x{g.Count()}"));
            var minutes = Enumerable.Range(0, Minutes).Select(i => firstMinute + i * 60L).ToList();

            // OnOneServer alone: exactly once a minute, and the every-server task once a minute in each process.
            Assert.Equal(
                Summary(minutes.SelectMany(static m => new[] { ("one-server", m), ("every-server", m), ("every-server", m) })),
                Summary(runs.Where(static r => r.Task != "one-server-no-overlap").Select(static r => (r.Task, r.Minute))));
            foreach (var minute in minutes)
                Assert.Equal([a.Id, b.Id], runs.Where(r => r.Task == "every-server" && r.Minute == minute).Select(static r => r.Pid).Order());

            // With WithoutOverlapping too: never twice in a minute, but a minute can be missed, the first one included. The
            // two hosts run their minutes as fast as they can, so one can be in minute N+1, holding the overlap lock, while
            // the other is still in minute N. Then, as in Laravel (Event::run creates the overlap mutex after
            // serverShouldRun), the slower process wins minute N's server mutex but skips the run because the task
            // overlaps. CI hit this for the first minute (runs at minutes 1, 3 and 4 of 5).
            var noOverlap = runs.Where(static r => r.Task == "one-server-no-overlap").ToList();
            Assert.NotEmpty(noOverlap);
            Assert.All(noOverlap.GroupBy(static r => r.Minute), static g => Assert.Single(g));
            Assert.All(noOverlap, r => Assert.Contains(r.Minute, minutes));
        }
        finally
        {
            if (store == "redis")
                await DeleteRedisKeysAsync();
        }
    }

    // Deletes this test's keys (its own prefix) from the database the host uses, and nothing else.
    private async Task DeleteRedisKeysAsync()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration);
        var database = redis.GetDatabase(3);
        foreach (var endpoint in redis.GetEndPoints())
            await foreach (var key in redis.GetServer(endpoint).KeysAsync(3, _prefix + "*"))
                await database.KeyDeleteAsync(key);
    }
}
