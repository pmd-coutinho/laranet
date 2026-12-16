using IssueTracker.Domain;
using LaraNet.Core.Auth;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace IssueTracker.Round4;

public sealed class AppServiceProvider : LaraNet.Core.DependencyInjection.ServiceProvider
{
    public override void Register(IServiceCollection services)
    {
        // Controllers and [Middleware<T>] types, plus every IRouteModelBinder<,> and IResourcePolicy<,>
        // class in this project, found by the source generator. A registration of your own overrides them.
        GeneratedRouteRegistry.RegisterControllers(services);

        services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
        services.AddAuthenticationChallenge("Bearer");
    }
}
