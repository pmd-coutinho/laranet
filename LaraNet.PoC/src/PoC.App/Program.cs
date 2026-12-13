using LaraNet.Core.Hosting;
using PoC.App.App.Providers;
using PoC.App.Routes;
using PoC.Data;

var port = 8080;
var connectionString = Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING");
var maxPoolSize = int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var envPool)
    ? envPool
    : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
var dataMode = (Environment.GetEnvironmentVariable("LARANET_DATA_MODE") ?? "direct").ToLowerInvariant();
var migrate = false;

for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPort))
    {
        port = parsedPort;
        i++;
    }
    else if (args[i] == "--connection-string" && i + 1 < args.Length)
    {
        connectionString = args[i + 1];
        i++;
    }
    else if (args[i] == "--db-max-pool-size" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPool))
    {
        maxPoolSize = parsedPool;
        i++;
    }
    else if (args[i] == "--data-mode" && i + 1 < args.Length)
    {
        dataMode = args[i + 1].ToLowerInvariant();
        i++;
    }
    else if (args[i] == "--migrate")
    {
        migrate = true;
    }
}

if (dataMode is not ("direct" or "helper"))
    throw new ArgumentException($"Unsupported --data-mode '{dataMode}'. Use: direct, helper.");

var useDataHelpers = dataMode == "helper";

if (migrate && !string.IsNullOrWhiteSpace(connectionString))
{
    await PostDatabaseInitializer.MigrateAndSeedAsync(connectionString);
}

await using var app = Application.Configure()
    .WithProviders(providers =>
    {
        providers.Add(new AppServiceProvider(connectionString, maxPoolSize));
    })
    .WithRoutes(routes =>
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            routes.Load<ApiRoutes>();
        else
            routes.Map(r => ApiRoutes.Define(r, useDataHelpers));
    })
    .Build();

await app.RunAsync(port);
