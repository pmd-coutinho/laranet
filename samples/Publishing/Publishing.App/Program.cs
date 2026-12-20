using System.Net;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Core.Routing;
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

var port = int.TryParse(Environment.GetEnvironmentVariable("LARANET_PORT"), out var envPort) && envPort > 0
    ? envPort
    : 8080;
var bindAddress = IPAddress.TryParse(Environment.GetEnvironmentVariable("LARANET_BIND_ADDRESS"), out var envBind)
    ? envBind
    : IPAddress.Any;
var shutdownTimeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("LARANET_SHUTDOWN_TIMEOUT_SECONDS"), out var envShutdown) && envShutdown > 0
    ? envShutdown
    : 30;
int? diagnosticsPort = int.TryParse(Environment.GetEnvironmentVariable("LARANET_DIAGNOSTICS_PORT"), out var envDiagPort) && envDiagPort > 0
    ? envDiagPort
    : null;
var enableMetrics = string.Equals(Environment.GetEnvironmentVariable("LARANET_METRICS"), "1", StringComparison.Ordinal) ||
    string.Equals(Environment.GetEnvironmentVariable("LARANET_METRICS"), "true", StringComparison.OrdinalIgnoreCase);
var connectionString = Environment.GetEnvironmentVariable("LARANET_CONNECTION_STRING");
var maxPoolSize = int.TryParse(Environment.GetEnvironmentVariable("LARANET_DB_MAX_POOL_SIZE"), out var envPool)
    ? envPool
    : PublishingDataServiceCollectionExtensions.DefaultMaxPoolSize;
var dataMode = (Environment.GetEnvironmentVariable("LARANET_DATA_MODE") ?? "direct").ToLowerInvariant();
var enableWorker = string.Equals(Environment.GetEnvironmentVariable("LARANET_ENABLE_WORKER"), "1", StringComparison.Ordinal) ||
    string.Equals(Environment.GetEnvironmentVariable("LARANET_ENABLE_WORKER"), "true", StringComparison.OrdinalIgnoreCase);
var workerPollMs = int.TryParse(Environment.GetEnvironmentVariable("LARANET_WORKER_POLL_MS"), out var envPollMs) && envPollMs > 0
    ? envPollMs
    : 25;
var workerRetryAfterSeconds = int.TryParse(Environment.GetEnvironmentVariable("LARANET_WORKER_RETRY_AFTER_SECONDS"), out var envRetryAfter) && envRetryAfter > 0
    ? envRetryAfter
    : 30;
var workerTimeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("LARANET_WORKER_TIMEOUT_SECONDS"), out var envWorkerTimeout) && envWorkerTimeout > 0
    ? envWorkerTimeout
    : 20;
var workerBaseRetryDelayMs = double.TryParse(Environment.GetEnvironmentVariable("LARANET_WORKER_BASE_RETRY_DELAY_SECONDS"), System.Globalization.CultureInfo.InvariantCulture, out var envRetrySec) && envRetrySec > 0
    ? envRetrySec * 1000.0
    : 250.0;
var migrate = false;
var migrateOnly = false;
string? sessionStore = null;

for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedPort))
    {
        port = parsedPort;
        i++;
    }
    else if (args[i] == "--bind-address" && i + 1 < args.Length && IPAddress.TryParse(args[i + 1], out var parsedBind))
    {
        bindAddress = parsedBind;
        i++;
    }
    else if (args[i] == "--shutdown-timeout-seconds" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedShutdown) && parsedShutdown > 0)
    {
        shutdownTimeoutSeconds = parsedShutdown;
        i++;
    }
    else if (args[i] == "--diagnostics-port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedDiagPort) && parsedDiagPort > 0)
    {
        diagnosticsPort = parsedDiagPort;
        i++;
    }
    else if (args[i] == "--metrics")
    {
        enableMetrics = true;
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
    else if (args[i] == "--worker-retry-after" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedRetryAfter) && parsedRetryAfter > 0)
    {
        workerRetryAfterSeconds = parsedRetryAfter;
        i++;
    }
    else if (args[i] == "--worker-timeout" && i + 1 < args.Length && int.TryParse(args[i + 1], out var parsedWorkerTimeout) && parsedWorkerTimeout > 0)
    {
        workerTimeoutSeconds = parsedWorkerTimeout;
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
    else if (args[i] == "--migrate-only")
    {
        migrate = true;
        migrateOnly = true;
    }
}

if (dataMode is not ("direct" or "helper"))
    throw new ArgumentException($"Unsupported --data-mode '{dataMode}'. Use: direct, helper.");

var useDataHelpers = dataMode == "helper";
var isProduction = string.Equals(Environment.GetEnvironmentVariable("APP_ENV"), "production", StringComparison.OrdinalIgnoreCase);
var separateDiagnostics = diagnosticsPort is not null;
// Security: in production, diagnostics/health/metrics are never exposed on the public port,
// even when LARANET_DIAGNOSTICS_PORT is unset.
var includePublicDiagnostics = !separateDiagnostics && !isProduction;

if (migrate)
{
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("--migrate/--migrate-only requires LARANET_CONNECTION_STRING or --connection-string.");
    await PostDatabaseInitializer.MigrateAndSeedAsync(connectionString);
    if (migrateOnly)
        return;
}

var builder = Application.Configure()
    .WithProviders(providers =>
    {
        providers.Add(new AppServiceProvider(
            connectionString,
            maxPoolSize,
            sessionStore: sessionStore,
            queueRetryAfterSeconds: workerRetryAfterSeconds,
            enableMetrics: enableMetrics));
    })
    .WithRoutes(routes =>
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            routes.Map(r => ApiRoutes.Define(r, useDataHelpers: null, includeDiagnostics: includePublicDiagnostics));
            routes.Load<WebRoutes>();
        }
        else
        {
            routes.Map(r => ApiRoutes.Define(r, useDataHelpers, includeDiagnostics: includePublicDiagnostics));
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
                PollInterval = TimeSpan.FromMilliseconds(workerPollMs),
                BaseRetryDelay = TimeSpan.FromMilliseconds(workerBaseRetryDelayMs),
            }));
            // M16: M5's notifications are queued jobs; this worker runs them (M5's PublicationNotificationWorker
            // remains for the Minimal API and Razor Pages baselines).
            services.AddQueueWorker(worker =>
            {
                worker.Queue = Publishing.App.App.Jobs.DeliverPublicationNotification.Queue;
                worker.Options.Sleep = Math.Max(0.01, workerPollMs / 1000.0);
                worker.Options.Timeout = workerTimeoutSeconds;
                worker.Options.MaxTries = NotificationDefaults.MaxAttempts;
            });
        });
}

await using var app = builder.Build(args);

IHttpKernel? diagnosticsKernel = null;
if (separateDiagnostics)
{
    var diagRouter = new RadixRouter();
    ApiRoutes.DefineDiagnostics(diagRouter, string.IsNullOrWhiteSpace(connectionString) ? null : useDataHelpers);
    diagnosticsKernel = new HttpKernel(app.Services, diagRouter);
}

var serverOptions = new ServerOptions
{
    BindAddress = bindAddress,
    ShutdownTimeout = TimeSpan.FromSeconds(shutdownTimeoutSeconds),
    DiagnosticsPort = diagnosticsPort,
    DiagnosticsKernel = diagnosticsKernel,
};

// --routes prints the route listing and exits; --port was read above (ParsePort accepts the same forms).
if (args.Contains("--aspnet-host") && !Application.IsRouteListingRequested(args) && app.ValidationErrors.Count == 0)
    await AspNetHost.RunAsync(app, Application.ParsePort(args, port));
else
    await app.RunAsync(args, defaultPort: port, serverOptions);
