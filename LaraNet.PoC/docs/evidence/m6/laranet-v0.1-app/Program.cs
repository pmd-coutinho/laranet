using IssueTracker.LaraNet;
using LaraNet.Core.Hosting;
using LaraNet.Generated;

var port = 5080;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port" && int.TryParse(args[i + 1], out var parsed))
        port = parsed;
}

var app = Application.Configure()
    .WithProviders(p => p.Add(new AppServiceProvider()))
    .WithRoutes(r => r.Map(GeneratedRouteRegistry.MapRoutes))
    .Build();

await app.RunAsync(port: port);
