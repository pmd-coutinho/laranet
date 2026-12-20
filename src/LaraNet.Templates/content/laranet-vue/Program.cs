using LaraNet.Core.Hosting;
using LaraNetVue.App.Providers;
using LaraNetVue.Routes;

var app = Application.Configure()
    .WithEnvironmentFile()
    .WithProviders(providers => providers.Add(new AppServiceProvider()))
    .WithRoutes(routes =>
    {
        routes.Map(WebRoutes.Map);
        routes.Map(AuthRoutes.Map);
        routes.Map(SettingsRoutes.Map);
    })
    .Build(args);

await app.RunAsync(args, defaultPort: 5000);
