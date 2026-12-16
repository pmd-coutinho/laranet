using LaraNet.Core.Hosting;
using LaraNet.Generated;
using IssueTracker.Round2;

var app = Application.Configure()
    .WithProviders(providers => providers.Add(new AppServiceProvider()))
    .WithRoutes(routes => routes.Map(GeneratedRouteRegistry.MapRoutes))
    .Build();

// Pass --port 5080 to override the default.
await app.RunAsync(args, defaultPort: 5082);
