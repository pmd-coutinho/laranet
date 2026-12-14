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
    .Build(args);   // a failed startup check is printed by RunAsync(args), which then exits with code 1

await app.RunAsync(args, defaultPort: 5080);
