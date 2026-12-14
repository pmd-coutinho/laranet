using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace IssueTracker.LaraNet;

public sealed class AppServiceProvider : global::LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        GeneratedRouteRegistry.RegisterControllers(services);
        services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
        services.AddRouteModelBinder<Issue, int, IssueBinder>();
        services.AddPolicy<User, Issue, IssuePolicy>();
    }

    public override void Boot(IServiceProvider app)
    {
    }
}
