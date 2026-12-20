using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Telescope;
using LaraNet.Telescope.Http;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// M28 Native AOT proof: exercises LaraNet.Telescope end-to-end under Native AOT against PostgreSQL.
var baseCs = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
    ?? "Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho";
var schema = $"telescope_aot_{Guid.NewGuid():N}";

await using (var admin = new NpgsqlConnection(baseCs))
{
    await admin.OpenAsync();
    await using var create = admin.CreateCommand();
    create.CommandText = $"CREATE SCHEMA {schema}";
    await create.ExecuteNonQueryAsync();
}

try
{
    var cs = $"{baseCs};Search Path={schema}";

    var services = new ServiceCollection();
    services.AddSingleton(new ApplicationEnvironment("local"));
    services.AddSingleton<ConfigRepository>();
    services.AddWeb();
    services.AddInertia();
    services.AddTelescope(o =>
    {
        o.ConnectionFactory = _ => new NpgsqlConnection(cs);
        o.FlushInterval = TimeSpan.FromMilliseconds(20);
    });

    var router = new RadixRouter();
    services.AddSingleton<IRouter>(router);

    await using var sp = services.BuildServiceProvider();
    var repo = sp.GetRequiredService<IEntriesRepository>();
    await repo.EnsureSchemaAsync();

    var telescope = sp.GetRequiredService<Telescope>();
    if (!telescope.IsEnabled || !telescope.IsRecording)
        throw new InvalidOperationException("Telescope should be enabled and recording in local environment.");

    var events = sp.GetRequiredService<EventDispatcher>();
    events.Dispatch(new LaraNet.Core.Logging.MessageLogged(
        LaraNet.Core.Logging.LogSeverity.Error,
        "AOT log entry",
        new Dictionary<string, object?> { ["password"] = "top-secret" },
        new Dictionary<string, object?>(),
        "single",
        DateTimeOffset.UtcNow));

    telescope.RecordDump("aot-dump-ok");
    await telescope.FlushAsync();

    var logs = await repo.GetAsync(EntryType.Log, new EntryQueryOptions { Limit = 5 });
    if (logs.Count != 1)
        throw new InvalidOperationException($"Expected 1 log entry, got {logs.Count}.");

    if (logs[0].Content["context"]?["password"]?.GetValue<string>() != TelescopeScrubber.Mask)
        throw new InvalidOperationException("Password in log context was not scrubbed before storage.");

    var dumps = await repo.GetAsync(EntryType.Dump, new EntryQueryOptions { Limit = 5 });
    if (dumps.Count != 1 || dumps[0].Content["dump"]?.GetValue<string>() != "aot-dump-ok")
        throw new InvalidOperationException("Dump entry was not recorded under AOT.");

    router.MapTelescope(sp.GetRequiredService<TelescopeOptions>());
    var kernel = new HttpKernel(sp, router);

    var ctx = new DefaultHttpContext();
    ctx.Request.Method = "GET";
    ctx.Request.Path = "/telescope/assets/telescope.js";
    var jsResp = await kernel.HandleAsync(new Request(ctx.Request), CancellationToken.None);
    if (jsResp.StatusCode != 200 || (jsResp.TryGetBodyPreview(4096)?.Length ?? 0) < 100)
        throw new InvalidOperationException($"Expected embedded telescope.js (200), got {jsResp.StatusCode}.");

    var htmlCtx = new DefaultHttpContext();
    htmlCtx.Request.Method = "GET";
    htmlCtx.Request.Path = "/telescope";
    var htmlResp = await kernel.HandleAsync(new Request(htmlCtx.Request), CancellationToken.None);
    var html = htmlResp.TryGetBodyPreview(65536) ?? string.Empty;
    if (htmlResp.StatusCode != 200 || !html.Contains("data-page=\"app\"", StringComparison.Ordinal) || !html.Contains("Telescope", StringComparison.Ordinal))
        throw new InvalidOperationException($"Expected Telescope Inertia dashboard (200), got {htmlResp.StatusCode}.");

    Console.WriteLine("Telescope Native AOT proof passed.");
    return 0;
}
finally
{
    try
    {
        await using var admin = new NpgsqlConnection(baseCs);
        await admin.OpenAsync();
        await using var drop = admin.CreateCommand();
        drop.CommandText = $"DROP SCHEMA IF EXISTS {schema} CASCADE";
        await drop.ExecuteNonQueryAsync();
    }
    catch { }
}
