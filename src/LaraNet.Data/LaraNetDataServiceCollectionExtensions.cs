using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LaraNet.Core.Events;
using LaraNet.Data.Diagnostics;
using LaraNet.Data.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
    /// <remarks>
    /// Safe to call from options built in every scope, as in
    /// <c>AddDbContext&lt;T&gt;((sp, o) =&gt; o.UseNpgsql(cs).AddLaraNetObservability(sp))</c>, and from many applications in
    /// one process (a test suite). EF Core keys its internal service provider on materialization interceptors and fails
    /// with <c>ManyServiceProvidersCreatedWarning</c> after 20 different ones, so every context gets the same process-wide
    /// <see cref="ModelHydrationInterceptor"/>, which reads the dispatcher from the context's options. The query
    /// interceptor is cached per dispatcher and connection name; the cache holds the dispatcher weakly.
    /// </remarks>
    public static DbContextOptionsBuilder AddLaraNetObservability(
        this DbContextOptionsBuilder optionsBuilder,
        IServiceProvider services,
        string? connectionName = null)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<IEventDispatcher>() is { } events)
        {
            ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new ObservabilityOptionsExtension(events));
            optionsBuilder.AddInterceptors(QueryInterceptors.For(events, connectionName), ModelHydrationInterceptor.PerContext);
        }
        return optionsBuilder;
    }

    /// <summary>One <see cref="QueryEventsInterceptor"/> per event dispatcher and connection name.</summary>
    private static class QueryInterceptors
    {
        // ConditionalWeakTable is thread-safe, hands every caller the same value, and drops it with the dispatcher.
        private static readonly ConditionalWeakTable<IEventDispatcher, ConcurrentDictionary<ConnectionKey, QueryEventsInterceptor>> Cache = new();

        public static QueryEventsInterceptor For(IEventDispatcher events, string? connectionName) =>
            Cache.GetValue(events, static _ => new ConcurrentDictionary<ConnectionKey, QueryEventsInterceptor>())
                .GetOrAdd(new ConnectionKey(connectionName), static (key, events) => new QueryEventsInterceptor(events, key.Name), events);

        // Wraps the name so that "no connection name" (null) is a dictionary key of its own.
        private readonly record struct ConnectionKey(string? Name);
    }
}
