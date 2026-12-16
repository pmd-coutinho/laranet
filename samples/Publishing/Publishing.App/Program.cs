using LaraNet.Core.Hosting;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Publishing.App.App.Providers;
using Publishing.App.Routes;
using Publishing.Data;

// M17: the PoC is a demo its scripts start without an .env, so it runs as APP_ENV=local unless an environment is set:
// a missing APP_KEY then logs a warning instead of stopping it. A deployment sets APP_ENV (or DOTNET_ENVIRONMENT) and APP_KEY.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_ENV")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"))
    && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")))
    Environment.SetEnvironmentVariable("APP_ENV", "local");

var port = 8080;
var connectionString = Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING");
var maxPoolSize = int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var envPool)
    ? envPool
    : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
var dataMode = (Environment.GetEnvironmentVariable("LARANET_DATA_MODE") ?? "direct").ToLowerInvariant();
var enableWorker = string.Equals(Environment.GetEnvironmentVariable("LARANET_ENABLE_WORKER"), "1", StringComparison.Ordinal) ||
    string.Equals(Environment.GetEnvironmentVariable("LARANET_ENABLE_WORKER"), "true", StringComparison.OrdinalIgnoreCase);
var workerPollMs = int.TryParse(Environment.GetEnvironmentVariable("LARANET_WORKER_POLL_MS"), out var envPollMs) && envPollMs > 0
    ? envPollMs
    : 250;
var migrate = false;
string? sessionStore = null;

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
    else if (args[i] == "--enable-worker")
    {
        enableWorker = true;
    }
    else if (args[i] == "--worker-poll-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPollMs) && parsedPollMs > 0)
    {
        workerPollMs = parsedPollMs;
        i++;
    }
    else if (args[i] == "--session-store" && i + 1 < args.Length)
    {
        sessionStore = args[i + 1];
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

var builder = Application.Configure()
    .WithProviders(providers =>
    {
        providers.Add(new AppServiceProvider(connectionString, maxPoolSize, sessionStore: sessionStore));
    })
    .WithRoutes(routes =>
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            routes.Load<ApiRoutes>();
            routes.Load<WebRoutes>();
        }
        else
        {
            routes.Map(r => ApiRoutes.Define(r, useDataHelpers));
            routes.Map(r => WebRoutes.Define(r, withDatabase: true));
        }
    });

if (enableWorker && !string.IsNullOrWhiteSpace(connectionString))
{
    builder
        .WithServices(services =>
        {
            MixedWorkload.Configure(services);
            services.Replace(ServiceDescriptor.Singleton(new NotificationWorkerOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(workerPollMs)
            }));
            // M16: M5's notifications are queued jobs; this worker runs them (M5's PublicationNotificationWorker
            // remains for the Minimal API and Razor Pages baselines).
            services.AddQueueWorker(worker =>
            {
                worker.Queue = Publishing.App.App.Jobs.DeliverPublicationNotification.Queue;
                worker.Options.Sleep = Math.Max(0.01, workerPollMs / 1000.0);
                worker.Options.MaxTries = NotificationDefaults.MaxAttempts;
            });
        });
}

await using var app = builder.Build(args);
// --routes prints the route listing and exits; --port was read above (ParsePort accepts the same forms).
if (args.Contains("--aspnet-host") && !Application.IsRouteListingRequested(args) && app.ValidationErrors.Count == 0)
    await AspNetHost.RunAsync(app, Application.ParsePort(args, port));
else
    await app.RunAsync(args, defaultPort: port);
