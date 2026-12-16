using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace IssueTracker.LaraNet;

public sealed class AppServiceProvider : global::LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        GeneratedRouteRegistry.RegisterControllers(services); // also IssueBinder and IssuePolicy
        services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
        services.AddAuthenticationChallenge("Bearer"); // the 401 from Authenticate and from [CurrentUser]/[Can]
    }

    public override void Boot(IServiceProvider app)
    {
    }
}
