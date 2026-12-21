using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Pulse;
using LaraNet.Pulse.Cards;
using LaraNet.Pulse.Http;
using LaraNet.Pulse.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PulseService = LaraNet.Pulse.Pulse;

// M28 Phase B Native AOT proof: exercises LaraNet.Pulse end-to-end under Native AOT against PostgreSQL.
var baseCs = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
    ?? "Host=127.0.0.1;Port=5432;Database=laranet_test;Username=pedrocoutinho";
var schema = $"pulse_aot_{Guid.NewGuid():N}";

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
    services.AddPulse(o =>
    {
        o.ConnectionFactory = _ => new NpgsqlConnection(cs);
        o.Recorders.SlowRequests.ThresholdMs = 100;
        o.Recorders.SlowQueries.ThresholdMs = 50;
    });

    var router = new RadixRouter();
    services.AddSingleton<IRouter>(router);

    await using var sp = services.BuildServiceProvider();
    var storage = sp.GetRequiredService<IPulseStorage>();
    await storage.EnsureSchemaAsync();

    var pulse = sp.GetRequiredService<PulseService>();
    if (!pulse.IsEnabled)
        throw new InvalidOperationException("Pulse should be enabled in local environment.");

    var events = sp.GetRequiredService<EventDispatcher>();
    var reqCtx = new DefaultHttpContext();
    reqCtx.Request.Method = "GET";
    reqCtx.Request.Path = "/aot-checkout";
    reqCtx.Request.QueryString = new QueryString("?token=aot_secret_123");
    events.Dispatch(new RequestHandled(
        new Request(reqCtx.Request),
        Response.Text("ok"),
        TimeSpan.FromMilliseconds(250),
        "/aot-checkout",
        null,
        0));

    events.Dispatch(new LaraNet.Core.Diagnostics.QueryExecuted(
        "pgsql",
        "SELECT * FROM users WHERE password = 'aot_raw_password'",
        [],
        TimeSpan.FromMilliseconds(200),
        null));

    await pulse.FlushAsync();

    var slowReqs = await storage.AggregateAsync("slow_request", ["count", "max"], PulsePeriod.OneHour);
    if (slowReqs.Count != 1)
        throw new InvalidOperationException($"Expected 1 slow_request row, got {slowReqs.Count}.");
    if (slowReqs[0].Key.Contains("aot_secret_123", StringComparison.Ordinal))
        throw new InvalidOperationException("Query string secret leaked into Pulse storage under AOT.");

    var slowQueries = await storage.AggregateAsync("slow_query", ["count", "max"], PulsePeriod.OneHour);
    if (slowQueries.Count != 1 || slowQueries[0].Key.Contains("aot_raw_password", StringComparison.Ordinal))
        throw new InvalidOperationException("SQL literal password leaked into Pulse storage under AOT.");

    var payload = await sp.GetRequiredService<PulseCardProvider>().ResolveAllAsync(PulsePeriod.OneHour);
    var builtInCards = payload["cards"]?.AsObject();
    if (builtInCards is null || builtInCards.Count < 9)
        throw new InvalidOperationException($"Expected at least 9 built-in cards, got {builtInCards?.Count ?? 0}.");

    router.MapPulse(sp.GetRequiredService<PulseOptions>());
    var kernel = new HttpKernel(sp, router);

    var jsCtx = new DefaultHttpContext();
    jsCtx.Request.Method = "GET";
    jsCtx.Request.Path = "/pulse/assets/pulse.js";
    var jsResp = await kernel.HandleAsync(new Request(jsCtx.Request), CancellationToken.None);
    if (jsResp.StatusCode != 200 || (jsResp.TryGetBodyPreview(4096)?.Length ?? 0) < 100)
        throw new InvalidOperationException($"Expected embedded pulse.js (200), got {jsResp.StatusCode}.");

    var htmlCtx = new DefaultHttpContext();
    htmlCtx.Request.Method = "GET";
    htmlCtx.Request.Path = "/pulse";
    var htmlResp = await kernel.HandleAsync(new Request(htmlCtx.Request), CancellationToken.None);
    var html = htmlResp.TryGetBodyPreview(65536) ?? string.Empty;
    if (htmlResp.StatusCode != 200 || !html.Contains("data-page=\"app\"", StringComparison.Ordinal) || !html.Contains("Pulse", StringComparison.Ordinal))
        throw new InvalidOperationException($"Expected Pulse Inertia dashboard (200), got {htmlResp.StatusCode}.");

    Console.WriteLine("Pulse Native AOT proof passed.");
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
