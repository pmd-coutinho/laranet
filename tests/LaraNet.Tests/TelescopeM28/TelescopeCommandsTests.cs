using System.Text.Json.Nodes;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Telescope;
using LaraNet.Telescope.Storage;
using TelescopeService = LaraNet.Telescope.Telescope;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.TelescopeM28;

[Collection("TelescopeM28")]
public sealed class TelescopeCommandsTests
{
    [Fact]
    public async Task All_Telescope_Artisan_Commands_Execute_Cleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"laranet-telescope-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var dbName = $"telescope_cmd_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        using var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(new ApplicationEnvironment("local"));
            services.AddSingleton(new ApplicationPaths(tempRoot));
            services.AddTelescope(o => o.ConnectionFactory = _ => new SqliteConnection(cs));

            await using var sp = services.BuildServiceProvider();
            var artisan = new Artisan(sp, sp.GetServices<CommandDescriptor>());

            // 1. telescope:install
            Assert.Equal(0, await artisan.CallAsync("telescope:install"));
            Assert.True(File.Exists(Path.Combine(tempRoot, "config", "telescope.json")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "app", "Providers", "TelescopeServiceProvider.cs")));

            // 2. telescope:publish --force
            Assert.Equal(0, await artisan.CallAsync("telescope:publish", new Dictionary<string, object?> { ["--force"] = true }));

            // Seed two entries
            var repo = sp.GetRequiredService<IEntriesRepository>();
            var logEntry = IncomingEntry.Make(EntryType.Log, new JsonObject { ["message"] = "cmd-test" });
            var exEntry = IncomingEntry.Make(EntryType.Exception, new JsonObject { ["message"] = "ex-test" });
            await repo.StoreAsync([logEntry, exEntry]);

            // 3. telescope:pause & telescope:resume
            var telescope = sp.GetRequiredService<TelescopeService>();
            Assert.Equal(0, await artisan.CallAsync("telescope:pause"));
            Assert.True(telescope.IsPaused);
            Assert.Equal(0, await artisan.CallAsync("telescope:resume"));
            Assert.False(telescope.IsPaused);

            // 4. telescope:list & telescope:show
            Assert.Equal(0, await artisan.CallAsync("telescope:list", new Dictionary<string, object?> { ["--json"] = true }));
            Assert.Equal(0, await artisan.CallAsync("telescope:show", new Dictionary<string, object?> { ["id"] = logEntry.Uuid.ToString("D"), ["--json"] = true }));

            // 5. telescope:prune --hours=0 --keep-exceptions
            Assert.Equal(0, await artisan.CallAsync("telescope:prune", new Dictionary<string, object?> { ["--hours"] = "0", ["--keep-exceptions"] = true }));
            Assert.Empty(await repo.GetAsync(EntryType.Log, new EntryQueryOptions()));
            Assert.Single(await repo.GetAsync(EntryType.Exception, new EntryQueryOptions()));

            // 6. telescope:clear
            Assert.Equal(0, await artisan.CallAsync("telescope:clear"));
            Assert.Empty(await repo.GetAsync(EntryType.Exception, new EntryQueryOptions()));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
