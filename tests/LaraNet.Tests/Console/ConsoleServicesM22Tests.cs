using LaraNet.Core.Cache;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Maintenance;
using LaraNet.Storage;
using LaraNet.Tests.Queue;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: the commands that moved under the console (storage:link, cache:*, queue:*) run through Artisan.</summary>
public sealed class ConsoleServicesM22Tests(QueueDatabaseFixture db) : IClassFixture<QueueDatabaseFixture>, IAsyncLifetime, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-services-").FullName;

    public Task InitializeAsync() => db.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static async Task<(int Code, string Output)> Run(Artisan artisan, params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await artisan.RunAsync(args, output, TextReader.Null);
        return (code, output.Fetch());
    }

    [Fact]
    public async Task Storage_link_and_unlink_run_from_the_applications_console()
    {
        var disk = Directory.CreateDirectory(Path.Combine(_root, "storage", "app", "public")).FullName;
        var link = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "public")).FullName, "storage");
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(new InMemoryEnvironmentStore())
            .WithServices(s => s.AddStorage(o => { o.AddPublic("public", v => v.Root = disk); o.Links[link] = disk; }))
            .Build([]);

        var (code, output) = await Run(app.Artisan, "storage:link");
        Assert.Equal(0, code);
        Assert.Equal($"\n   INFO  The [{link}] link has been connected to [{disk}].  \n\n", output);
        Assert.Equal(disk, new DirectoryInfo(link).LinkTarget);

        (code, output) = await Run(app.Artisan, "storage:link");
        Assert.Equal(0, code);
        Assert.Contains($"The [{link}] link already exists.", output, StringComparison.Ordinal);

        Assert.Equal(0, (await Run(app.Artisan, "storage:link", "--relative", "--force")).Code);
        Assert.False(Path.IsPathRooted(new DirectoryInfo(link).LinkTarget));

        (code, output) = await Run(app.Artisan, "storage:unlink");
        Assert.Equal(0, code);
        Assert.False(Directory.Exists(link));
    }

    [Fact]
    public async Task Cache_clear_and_forget_use_the_cache_manager()
    {
        await using var app = Application.Configure().WithBasePath(_root).WithEnvironmentStore(new InMemoryEnvironmentStore())
            .WithServices(static s => s.AddCache(static c => c.AddArray("array")))
            .Build([]);
        var cache = app.Services.GetRequiredService<CacheManager>().Store();
        await cache.PutAsync("a", "1", TimeSpan.FromMinutes(5));
        await cache.PutAsync("b", "2", TimeSpan.FromMinutes(5));

        var (code, output) = await Run(app.Artisan, "cache:forget", "a");
        Assert.Equal(0, code);
        Assert.Equal("\n   INFO  The [a] key has been removed from the cache.  \n\n", output);
        Assert.False(await cache.HasAsync("a"));

        await cache.Tags(["people"]).PutAsync("taylor", "1", TimeSpan.FromMinutes(5));
        await cache.Tags(["posts"]).PutAsync("hello", "1", TimeSpan.FromMinutes(5));
        Assert.Equal(0, (await Run(app.Artisan, "cache:clear", "--tags=people")).Code);
        Assert.False(await cache.Tags(["people"]).HasAsync("taylor"));
        Assert.True(await cache.Tags(["posts"]).HasAsync("hello"));
        Assert.True(await cache.HasAsync("b"));

        (code, output) = await Run(app.Artisan, "cache:clear");
        Assert.Equal(0, code);
        Assert.Equal("\n   INFO  Application cache cleared successfully.  \n\n", output);
        Assert.False(await cache.HasAsync("b"));

        (code, output) = await Run(app.Artisan, "cache:clear", "nope");
        Assert.Equal(1, code);
        Assert.Contains("Cache store [nope] is not defined.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Queue_commands_keep_their_behaviour_under_the_console()
    {
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new FailingJob("a"));
        await host.Bus.Dispatch(new FailingJob("b"));
        await host.DrainAsync();
        var ids = await host.Failer.IdsAsync();
        var artisan = new Artisan(host.Services, FrameworkCommands.All());

        var (code, output) = await Run(artisan, "queue:failed");
        Assert.Equal(0, code);
        Assert.Contains(typeof(FailingJob).FullName!, output, StringComparison.Ordinal);

        (code, output) = await Run(artisan, "queue:forget", ids[0]);
        Assert.Equal(0, code);
        Assert.Contains("Failed job deleted successfully.", output, StringComparison.Ordinal);
        Assert.Equal(1, (await Run(artisan, "queue:forget", ids[0])).Code);

        (code, output) = await Run(artisan, "queue:forget");
        Assert.Equal(1, code);
        Assert.Contains("Not enough arguments (missing: \"id\").", output, StringComparison.Ordinal);

        Assert.Equal(0, (await Run(artisan, "queue:retry", "all")).Code);
        Assert.Equal(0, await host.Failer.CountAsync());

        (code, output) = await Run(artisan, "queue:work", "database", "--queue=default", "--max-jobs=1", "--sleep=0", "--tries=1", "--memory=0");
        Assert.Equal(0, code);
        Assert.Contains("Processing jobs from the [default] queue.", output, StringComparison.Ordinal);
        Assert.Equal(1, await host.Failer.CountAsync());

        Assert.Equal(0, (await Run(artisan, "queue:flush")).Code);
        Assert.Equal(0, await host.Failer.CountAsync());
    }

    private sealed class Down : IMaintenanceMode
    {
        public ValueTask ActivateAsync(MaintenanceModeData data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DeactivateAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<bool> ActiveAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<MaintenanceModeData?> DataAsync(CancellationToken ct = default) => ValueTask.FromResult<MaintenanceModeData?>(new MaintenanceModeData());
    }

    [Fact]
    public async Task Queue_clear_asks_first_in_production()
    {
        // ConfirmableTrait, as Laravel's queue:clear: the environment is production (no app.env), -n answers no.
        await using var host = QueueHost.Create(db);
        await host.Bus.Dispatch(new RecordJob("kept"));
        var artisan = new Artisan(host.Services, FrameworkCommands.All());

        var (code, output) = await Run(artisan, "queue:clear", "database", "-n");
        Assert.Equal(1, code);
        Assert.Contains("APPLICATION IN PRODUCTION", output, StringComparison.Ordinal);
        Assert.Contains("Command cancelled.", output, StringComparison.Ordinal);
        Assert.Equal(1, await host.Queue.Connection("database").SizeAsync("default"));

        (code, output) = await Run(artisan, "queue:clear", "database", "--force");
        Assert.Equal(0, code);
        Assert.Contains("Cleared 1 jobs from the [default] queue", output, StringComparison.Ordinal);
        Assert.Equal(0, await host.Queue.Connection("database").SizeAsync("default"));
    }

    [Fact]
    public async Task The_worker_takes_no_job_while_the_application_is_down_unless_forced()
    {
        await using var host = QueueHost.Create(db, services: static s => s.AddSingleton<IMaintenanceMode>(new Down()));
        await host.Bus.Dispatch(new RecordJob("while down"));

        // Laravel's daemon pauses while down; with nothing taken, --stop-when-empty ends it.
        await host.DrainAsync();
        Assert.Empty(host.Ledger.Entries);
        Assert.Equal(1, await host.Queue.Connection("database").SizeAsync("default"));

        await host.DrainAsync(configure: static o => o.Force = true);
        Assert.Equal(["while down"], host.Ledger.Entries);
    }
}
