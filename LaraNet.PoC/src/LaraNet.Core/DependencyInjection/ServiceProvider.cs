using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.DependencyInjection;

/// <summary>
/// Laravel-style two-phase ServiceProvider.
/// Phase 1 (Register): Bind services, factories, and configurations into the container.
/// Phase 2 (Boot): Resolve services, attach listeners, and perform post-build initialization.
/// </summary>
public abstract class ServiceProvider
{
    public virtual void Register(IServiceCollection services) { }

    public virtual void Boot(IServiceProvider app) { }
}
