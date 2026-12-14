using LaraNet.Core.Hosting;
using LaraNet.Generated;
using IssueTracker.Round4;

var app = Application.Configure()
    .WithProviders(providers => providers.Add(new AppServiceProvider()))
    .WithRoutes(routes => routes.Map(GeneratedRouteRegistry.MapRoutes))
    .Build(args);   // args: with --routes, validation errors are listed instead of thrown

// Pass --port 5080 to override the default. --routes lists every route and exits.
await app.RunAsync(args, defaultPort: 5143);
