using LaraNet.Core.Hosting;
using LaraNet.Generated;
using LaraNetApi;

var app = Application.Configure()
    .WithProviders(providers => providers.Add(new AppServiceProvider()))
    .WithRoutes(routes => routes.Map(GeneratedRouteRegistry.MapRoutes))
    .Build(args);   // a failed startup check is printed by RunAsync(args), which then exits with code 1

// Pass --port 5080 to override the default. --routes lists every route and exits.
await app.RunAsync(args, defaultPort: 8080);
