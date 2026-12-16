using LaraNet.Core.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// M7 experiment. ASP.NET Core owns the transport and process lifetime. The application still
// owns its container, routing, request scopes, middleware, controller dispatch and workers.
internal static class AspNetHost
{
    public static async Task RunAsync(Application app, int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // Register existing instances: IHost starts/stops them, LaraNet disposes them.
        foreach (var worker in app.Services.GetServices<IHostedService>())
            builder.Services.AddSingleton(worker);

        await using var host = builder.Build();
        var bridge = new FrameworkHttpApplication(app.Kernel);
        host.Run(context => bridge.ProcessRequestAsync((DefaultHttpContext)context));
        await host.RunAsync();
    }
}
