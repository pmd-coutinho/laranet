using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using PoC.App.App.Http.Middleware;
using PoC.App.App.Models;
using PoC.Data;

namespace PoC.App.Routes;

public sealed class ApiRoutes : IRouteDefinition
{
    public static void Define(IRouter router)
    {
        // Scenario 1: Plaintext baseline
        router.Get("/health", GeneratedDispatchers.HealthController_Check);

        // Runtime GC / allocation diagnostics endpoint for benchmark harness
        router.Get("/_diagnostics/gc", static (_, _) =>
        {
            var payload = $"{{\"isServerGC\":{(System.Runtime.GCSettings.IsServerGC ? "true" : "false")},\"totalAllocatedBytes\":{GC.GetTotalAllocatedBytes(precise: true)},\"gen0\":{GC.CollectionCount(0)},\"gen1\":{GC.CollectionCount(1)},\"gen2\":{GC.CollectionCount(2)},\"pauseTicks\":{GC.GetTotalPauseDuration().Ticks},\"heapBytes\":{GC.GetTotalMemory(false)},\"threadCount\":{ThreadPool.ThreadCount},\"pendingWorkItems\":{ThreadPool.PendingWorkItemCount}}}";
            return ValueTask.FromResult(Response.Text(payload));
        });

        // Database pool & SQL diagnostics endpoint for benchmark harness
        router.Get("/_diagnostics/db", static (services, _) =>
        {
            var tracker = services.GetRequiredService<DbDiagnosticsTracker>();
            return ValueTask.FromResult(Response.Json(tracker.Snapshot(), AppJsonContext.Default.DbDiagnosticsSnapshot));
        });

        // API v1 fluent group
        router.Prefix("api/v1").Group(api =>
        {
            // Scenario 2: Parameterized JSON read
            api.Get("users/{id:int}", GeneratedDispatchers.UserController_Show);

            // Compile-time Route Model Binding (slug -> Post, auto-404 on miss) & Draft creation
            api.Get("posts/{post}", GeneratedDispatchers.PostController_Show);
            api.Post("posts", GeneratedDispatchers.PostController_Store);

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
