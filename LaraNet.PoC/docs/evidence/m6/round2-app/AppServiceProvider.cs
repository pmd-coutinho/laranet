using IssueTracker.Domain;
using IssueTracker.Round2.Http;
using LaraNet.Core.Auth;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace IssueTracker.Round2;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        // Controllers and [Middleware<T>] types found by the source generator.
        GeneratedRouteRegistry.RegisterControllers(services);

        services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
        services.AddRouteModelBinder<Issue, int, IssueBinder>();
        services.AddPolicy<User, Issue, IssuePolicy>();
    }
}
