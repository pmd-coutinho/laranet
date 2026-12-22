using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LaraNet.Core.Diagnostics;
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
    /// Attaches <see cref="QueryEventsInterceptor"/> when an <see cref="IEventDispatcher"/> is registered in
    /// <paramref name="services"/>, and <see cref="ModelHydrationInterceptor"/> when something listens to
    /// <see cref="ModelHydrated"/> (or an <see cref="IModelHydrationDemand"/> says one will) at the moment the options are
    /// built, or <paramref name="alwaysTrackHydration"/> is true. The query interceptor short-circuits with zero allocations
    /// when no listener is subscribed. Without a hydration listener the context materializes rows exactly as it would
    /// without observability (no per-row cost at all).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Safe to call from options built in every scope, as in
    /// <c>AddDbContext&lt;T&gt;((sp, o) =&gt; o.UseNpgsql(cs).AddLaraNetObservability(sp))</c>, and from many applications in
    /// one process (a test suite). EF Core keys its internal service provider on materialization interceptors and fails
    /// with <c>ManyServiceProvidersCreatedWarning</c> after 20 different ones, so every context gets the same process-wide
    /// <see cref="ModelHydrationInterceptor"/>, which reads the dispatcher from the context's options. The query
    /// interceptor is cached per dispatcher and connection name; the cache holds the dispatcher weakly.
    /// </para>
    /// <para>
    /// Any materialization interceptor makes EF Core materialize every row through a slower path (about 1.2 µs and 670 B per
    /// row), and EF decides that when the options are built, so the hydration interceptor is attached per context
    /// only while a <see cref="ModelHydrated"/> listener exists. Subscribe the listener before the contexts that should report
    /// are created (in a service provider's registration; a scoped context is built per scope, so the next scope sees a
    /// listener added later). A context built before the first listener existed keeps materializing without events; pass
    /// <c>alwaysTrackHydration: true</c> for a long-lived context whose listener may arrive after it. That includes
    /// <c>AddDbContextPool</c> and <c>AddDbContextFactory</c> (whose options are singletons unless you pass a shorter lifetime),
    /// which build their options once. Whether an
    /// <see cref="IModelHydrationDemand"/> wants the interceptor is asked once per application, not in every scope.
    /// </para>
    /// </remarks>
    public static DbContextOptionsBuilder AddLaraNetObservability(
        this DbContextOptionsBuilder optionsBuilder,
        IServiceProvider services,
        string? connectionName = null,
        bool alwaysTrackHydration = false)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<IEventDispatcher>() is { } events)
        {
            ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new ObservabilityOptionsExtension(events));
            optionsBuilder.AddInterceptors(QueryInterceptors.For(events, connectionName));
            if (alwaysTrackHydration || events.HasListeners<ModelHydrated>() || HydrationWanted(events, services))
                optionsBuilder.AddInterceptors(ModelHydrationInterceptor.PerContext);
        }
        return optionsBuilder;
    }

    // What the registered demands say cannot change once the application runs (Telescope's depends on its options), so it is asked
    // once per application (per dispatcher) and not in every scope: an installed but disabled Telescope then costs a lookup.
    private static readonly ConditionalWeakTable<IEventDispatcher, StrongBox<bool>> DemandCache = new();

    private static bool HydrationWanted(IEventDispatcher events, IServiceProvider services)
    {
        if (DemandCache.TryGetValue(events, out var known))
            return known.Value;
        var wanted = false;
        foreach (var demand in services.GetServices<IModelHydrationDemand>())
        {
            if (demand.Wanted)
            {
                wanted = true;
                break;
            }
        }
        return DemandCache.GetValue(events, _ => new StrongBox<bool>(wanted)).Value;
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
