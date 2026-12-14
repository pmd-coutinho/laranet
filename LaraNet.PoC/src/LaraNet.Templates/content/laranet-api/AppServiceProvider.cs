using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetApi;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        // Controllers and [Middleware<T>] types, plus every IRouteModelBinder<,> and IResourcePolicy<,>
        // class in this project, found by the source generator. A registration of your own overrides them.
        GeneratedRouteRegistry.RegisterControllers(services);

        // Register your own services here, for example:
        // services.AddSingleton<IIssueStore, InMemoryIssueStore>();
    }
}
