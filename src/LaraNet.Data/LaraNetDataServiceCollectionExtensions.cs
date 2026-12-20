using LaraNet.Core.Events;
using LaraNet.Data.Diagnostics;
using LaraNet.Data.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data;

public static class LaraNetDataServiceCollectionExtensions
{
    public static IServiceCollection AddLaraNetData<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddTransient<ITransactionRunner<TDbContext>, EfTransactionRunner<TDbContext>>();
        return services;
    }

    /// <summary>
    /// Attaches <see cref="QueryEventsInterceptor"/> and <see cref="ModelHydrationInterceptor"/> when an
    /// <see cref="IEventDispatcher"/> is registered in <paramref name="services"/>. Both short-circuit with zero
    /// allocations when no listener is subscribed.
    /// </summary>
    public static DbContextOptionsBuilder AddLaraNetObservability(
        this DbContextOptionsBuilder optionsBuilder,
        IServiceProvider services,
        string? connectionName = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<IEventDispatcher>() is { } events)
            optionsBuilder.AddInterceptors(new QueryEventsInterceptor(events, connectionName), new ModelHydrationInterceptor(events));
        return optionsBuilder;
    }
}
