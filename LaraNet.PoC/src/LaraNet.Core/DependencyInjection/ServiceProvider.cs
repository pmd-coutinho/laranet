using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.DependencyInjection;

/// <summary>
/// Laravel-style two-phase ServiceProvider.
/// Phase 1 (Register): Bind services, factories, and configurations into the container.
/// Phase 2 (Boot): Resolve services, attach listeners, and perform post-build initialization.
/// </summary>
public abstract class ServiceProvider
{
    /// <summary>
    /// True while the application is built with <c>Build(args)</c> for a route listing (<c>--routes</c>).
    /// <see cref="Register"/> and <see cref="Boot"/> still run, because the listing needs the real registrations,
    /// but the server and workers never start. Check it in <see cref="Boot"/> to skip work the listing does not need,
    /// such as migrating or warming a database or opening connections. Always false with <c>Build()</c>.
    /// </summary>
    public bool IsListingRoutes { get; internal set; }

    public virtual void Register(IServiceCollection services) { }

    public virtual void Boot(IServiceProvider app) { }
}
