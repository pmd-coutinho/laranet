using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Publishing.App.App.Http.Middleware;
using Publishing.App.App.Models;
using Publishing.Data;

namespace Publishing.App.Routes;

public sealed class ApiRoutes : IRouteDefinition
{
    public static void Define(IRouter router) => Define(router, useDataHelpers: null, includeDiagnostics: true);

    public static void DefineDiagnostics(IRouter router, bool? useDataHelpers)
    {
        // Scenario 1: Plaintext baseline / readiness health check
        router.Get("/health", GeneratedDispatchers.HealthController_Check);

        // Runtime GC / allocation diagnostics endpoint for benchmark harness
        router.Get("/_diagnostics/gc", static (_, _) =>
        {
            var payload = MixedWorkload.GcSnapshot();
            return ValueTask.FromResult(Response.Text(payload));
        });

        // Database pool & SQL diagnostics endpoint for benchmark harness
        var dataMode = useDataHelpers switch { true => "helper", false => "direct", null => "inmemory" };
        router.Get("/_diagnostics/db", (services, _) =>
        {
            var tracker = services.GetRequiredService<DbDiagnosticsTracker>();
            return ValueTask.FromResult(Response.Json(tracker.Snapshot(), AppJsonContext.Default.DbDiagnosticsSnapshot)
                .WithHeader("X-Data-Mode", dataMode));
        });

        // Optional per-command timing trace for the benchmark harness (disabled unless configured)
        router.Get("/_diagnostics/db/trace", static (services, _) =>
            ValueTask.FromResult(Response.Text(services.GetRequiredService<DbDiagnosticsTracker>().FlushCommandTrace())));

        // Background notification worker & receiver diagnostics endpoint
        router.Get("/_diagnostics/notifications", (services, _) =>
        {
            var receiver = services.GetRequiredService<DeduplicatingNotificationReceiver>();
            var workerEnabled = services.GetServices<IHostedService>().Any(static s => s is PublicationNotificationWorker
                || s is LaraNet.Core.Queue.QueueWorkerService { Options.Queue: Publishing.App.App.Jobs.DeliverPublicationNotification.Queue });
            return ValueTask.FromResult(Response.Json(
                receiver.Snapshot(workerEnabled),
                AppJsonContext.Default.NotificationDiagnosticsSnapshot));
        });

        // M8 pilot telemetry snapshot (no personal data; intended for loopback diagnostics port only).
        // Non-destructive by default so manual curls do not steal samples from the collector; pass ?reset=1 to drain.
        router.Get("/_diagnostics/metrics", static async (services, request) =>
        {
            var collector = services.GetRequiredService<Publishing.App.App.Services.PilotMetricsCollector>();
            var dataSource = services.GetService<Npgsql.NpgsqlDataSource>();
            var resetVal = request.Query("reset");
            var reset = resetVal == "1" || string.Equals(resetVal, "true", StringComparison.OrdinalIgnoreCase);
            var json = await collector.RenderJsonSnapshotAsync(dataSource, request.Aborted, reset).ConfigureAwait(false);
            return Response.Text(json).WithHeader("Content-Type", "application/json; charset=utf-8");
        });
    }

    // Only the PostgreSQL host selects a publishing controller.
    public static void Define(IRouter router, bool? useDataHelpers, bool includeDiagnostics = true)
    {
        if (includeDiagnostics)
            DefineDiagnostics(router, useDataHelpers);

        // API v1 fluent group
        router.Prefix("api/v1").Group(api =>
        {
            // Scenario 2: Parameterized JSON read
            api.Get("users/{id:int}", GeneratedDispatchers.UserController_Show);

            // Compile-time Route Model Binding (slug -> Post, auto-404 on miss) & Draft creation
            api.Get("posts/{post}", GeneratedDispatchers.PostController_Show);
            api.Post("posts", GeneratedDispatchers.PostController_Store);

            // M20: a post's cover image, readable by anyone (the upload is author-only, below).
            api.Get("posts/{slug}/cover", GeneratedDispatchers.PostCoverController_Show);

            // M3: Data access endpoints (direct EF Core vs optional LaraNet.Data helpers)
            if (useDataHelpers == true)
            {
                api.Get("published-posts/{slug}", GeneratedDispatchers.HelperPublishingController_ShowPublished);
                api.Get("posts", GeneratedDispatchers.HelperPublishingController_Index);
                api.Post("posts/{slug}/publish", GeneratedDispatchers.HelperPublishingController_Publish);
            }
            else if (useDataHelpers == false)
            {
                api.Get("published-posts/{slug}", GeneratedDispatchers.DirectPublishingController_ShowPublished);
                api.Get("posts", GeneratedDispatchers.DirectPublishingController_Index);
                api.Post("posts/{slug}/publish", GeneratedDispatchers.DirectPublishingController_Publish);
            }

            // M4 & M5: Authenticated owner-only draft edit & notification inspection (PostgreSQL host)
            if (useDataHelpers is not null)
            {
                api.Get("notifications", GeneratedDispatchers.DirectPublishingController_ListNotifications);
                api.Get("notifications/{eventId}", GeneratedDispatchers.DirectPublishingController_ShowNotification);

                api.Middleware<CorrelationIdMiddleware>()
                   .Middleware<AuthorAuthenticationMiddleware>()
                   .Group(authored =>
                   {
                       authored.Put("posts/{post}", GeneratedDispatchers.DirectPublishingController_UpdateDraft);

                       // M20: only the post's author may upload its cover (public disk or S3).
                       authored.Post("posts/{post}/cover", GeneratedDispatchers.PostCoverController_Store);

                       // M18: the author's database notifications.
                       authored.Get("me/notifications", Publishing.App.App.Notifications.NotificationInbox.Index);
                       authored.Post("me/notifications/{id}/read", Publishing.App.App.Notifications.NotificationInbox.MarkAsRead);
                   });
            }

            // Scenario 3: Complex 3-middleware pipeline + scoped DI + JSON body + 201 Created
            api.Middleware<RequestTimingMiddleware>()
               .Middleware<CorrelationIdMiddleware>()
               .Middleware<AuthMiddleware>()
               .Group(secured =>
               {
                   secured.Post("users", GeneratedDispatchers.UserController_Store);
               });
        });
    }
}
