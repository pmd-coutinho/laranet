using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetApi;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        // Controllers and [Middleware<T>] types found by the source generator.
        GeneratedRouteRegistry.RegisterControllers(services);

        // Register your services, route model binders and policies here, for example:
        // services.AddSingleton<IIssueStore, InMemoryIssueStore>();
        // services.AddRouteModelBinder<Issue, int, IssueBinder>();
        // services.AddPolicy<User, Issue, IssuePolicy>();
    }
}
