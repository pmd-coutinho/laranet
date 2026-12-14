using IssueTracker.Domain;
using IssueTracker.Round3.Http;
using LaraNet.Core.Auth;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace IssueTracker.Round3;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        // Controllers and [Middleware<T>] types found by the source generator.
        GeneratedRouteRegistry.RegisterControllers(services);

        services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
        services.AddSingleton<IAuthorizationResponses, BearerResponses>();
    }
}
