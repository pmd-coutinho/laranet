using IssueTracker.Domain;
using IssueTracker.LaraNet;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Generated;

var app = Application.Configure()
    .WithProviders(p => p.Add(new AppServiceProvider()))
    .WithRoutes(r => r.Map(router =>
    {
        GeneratedRouteRegistry.MapRoutes(router);
        if (BenchmarkDiagnostics.Enabled)
            router.Get(BenchmarkDiagnostics.Path, static (_, _) => ValueTask.FromResult(Response.Text(BenchmarkDiagnostics.GcSnapshotJson())));
    }))
    .Build(args);   // args: with --routes, validation errors are listed instead of thrown

await app.RunAsync(args, defaultPort: 5080);
