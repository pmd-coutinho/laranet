using System.Linq.Expressions;
using LaraNet.Core.Cli;
using LaraNet.Core.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Laravel's <c>Prunable</c> trait (M23): <c>model:prune</c> loads the models <see cref="Prunable"/> selects, in chunks
/// by primary key, calls <see cref="PruningAsync"/> on each and deletes it with the model events (a soft-deletable
/// model is force deleted). Register the model with <c>services.AddPrunable&lt;AppDb, Post&gt;()</c>.
/// </summary>
public interface IPrunable<TSelf> where TSelf : class, IPrunable<TSelf>
{
    /// <summary>The models to prune (<c>prunable()</c>), from the entity's query.</summary>
    static abstract IQueryable<TSelf> Prunable(IQueryable<TSelf> query);

    /// <summary>The chunk size for this model (<c>$prunableChunkSize</c>); null uses <c>--chunk</c>.</summary>
    static virtual int? PrunableChunkSize => null;

    /// <summary>Runs before the model is deleted (<c>pruning()</c>), for example to delete its files.</summary>
    ValueTask PruningAsync(CancellationToken ct) => default;
}

/// <summary>
/// Laravel's <c>MassPrunable</c> trait (M23): <c>model:prune</c> deletes the models <see cref="Prunable"/> selects with
/// <c>DELETE</c> queries of at most a chunk each, without loading them and without model events.
/// </summary>
public interface IMassPrunable<TSelf> where TSelf : class, IMassPrunable<TSelf>
{
    /// <summary>The models to prune (<c>prunable()</c>), from the entity's query.</summary>
    static abstract IQueryable<TSelf> Prunable(IQueryable<TSelf> query);

    /// <summary>The chunk size for this model (<c>$prunableChunkSize</c>); null uses <c>--chunk</c>.</summary>
    static virtual int? PrunableChunkSize => null;
}

/// <summary>Laravel's <c>ModelsPruned</c> event: <see cref="Count"/> models of <see cref="Model"/> pruned so far.</summary>
public sealed record ModelsPruned(string Model, int Count);

/// <summary>Laravel's <c>ModelPruningStarting</c> event.</summary>
public sealed record ModelPruningStarting(IReadOnlyList<string> Models);

/// <summary>Laravel's <c>ModelPruningFinished</c> event.</summary>
public sealed record ModelPruningFinished(IReadOnlyList<string> Models);

/// <summary>A model <c>model:prune</c> can prune, registered with <c>AddPrunable</c>.</summary>
public sealed class PrunableModel
{
    internal PrunableModel(Type type, Func<IServiceProvider, int, Func<int, ValueTask>, CancellationToken, Task<int>> prune, Func<IServiceProvider, CancellationToken, Task<int>> count, int? chunkSize)
    {
        Type = type;
        PruneAsync = prune;
        CountAsync = count;
        ChunkSize = chunkSize;
    }

    /// <summary>The model type.</summary>
    public Type Type { get; }

    /// <summary>The name <c>model:prune</c> prints and matches (<c>--model</c>, <c>--except</c>): the full type name.</summary>
    public string Name => Type.FullName ?? Type.Name;

    internal int? ChunkSize { get; }

    // Prunes in chunks of the given size; the callback gets the running total after each chunk. Returns the total.
    internal Func<IServiceProvider, int, Func<int, ValueTask>, CancellationToken, Task<int>> PruneAsync { get; }

    internal Func<IServiceProvider, CancellationToken, Task<int>> CountAsync { get; }

    internal bool Matches(string name)
        => string.Equals(name, Name, StringComparison.Ordinal) || string.Equals(name, Type.Name, StringComparison.Ordinal)
           || name.Replace('\\', '.').EndsWith("." + Type.Name, StringComparison.Ordinal) && Name.EndsWith(name.Replace('\\', '.'), StringComparison.Ordinal);
}

/// <summary>Registers prunable models and the <c>model:prune</c> command.</summary>
public static class PrunableServiceCollectionExtensions
{
    /// <summary>Makes <typeparamref name="TModel"/> prunable by <c>model:prune</c>, through <typeparamref name="TContext"/> from a scope.</summary>
    public static IServiceCollection AddPrunable<TContext, TModel>(this IServiceCollection services)
        where TContext : DbContext
        where TModel : class, IPrunable<TModel>
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new PrunableModel(typeof(TModel), Pruner<TContext, TModel>.PruneAsync, Pruner<TContext, TModel>.CountAsync, TModel.PrunableChunkSize));
        return services.AddPruneCommand();
    }

    /// <summary>Makes <typeparamref name="TModel"/> mass prunable by <c>model:prune</c>, through <typeparamref name="TContext"/> from a scope.</summary>
    public static IServiceCollection AddMassPrunable<TContext, TModel>(this IServiceCollection services)
        where TContext : DbContext
        where TModel : class, IMassPrunable<TModel>
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new PrunableModel(typeof(TModel), MassPruner<TContext, TModel>.PruneAsync, MassPruner<TContext, TModel>.CountAsync, TModel.PrunableChunkSize));
        return services.AddPruneCommand();
    }

    private static IServiceCollection AddPruneCommand(this IServiceCollection services)
    {
        if (!services.Any(static d => d.ServiceType == typeof(CommandDescriptor) && d.ImplementationInstance is CommandDescriptor { Name: "model:prune" }))
        {
            services.AddSingleton(CommandDescriptor.Parse(
                "model:prune {--model=* : Class names of the models to be pruned} {--except=* : Class names of the models to be excluded from pruning} {--path=* : Absolute path(s) to directories where models are located} {--chunk=1000 : The number of models to retrieve per chunk of models to be deleted} {--pretend : Display the number of prunable records found instead of deleting them}",
                static _ => new PruneCommand(), "Prune models that are no longer needed"));
        }
        return services;
    }

    private static IQueryable<T> Source<T>(DbContext db) where T : class
    {
        IQueryable<T> query = db.Set<T>();
        // Laravel prunes soft-deleted models too (withTrashed), and force deletes them.
        return typeof(ISoftDeletes).IsAssignableFrom(typeof(T)) ? SoftDeletes.Lift(query) : query;
    }

    private static class Pruner<TContext, TModel> where TContext : DbContext where TModel : class, IPrunable<TModel>
    {
        public static async Task<int> CountAsync(IServiceProvider services, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TContext>();
            return await TModel.Prunable(Source<TModel>(db)).CountAsync(ct).ConfigureAwait(false);
        }

        // Laravel's Prunable::pruneAll: chunkById, then prune() (pruning(), then delete or forceDelete) for each model.
        public static async Task<int> PruneAsync(IServiceProvider services, int chunkSize, Func<int, ValueTask> pruned, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TContext>();
            var key = ModelQueryExtensions.KeyProperty(db.Model.FindEntityType(typeof(TModel))
                ?? throw new InvalidOperationException($"{typeof(TModel).Name} is not an entity type of {typeof(TContext).Name}."));
            var total = 0;
            object? last = null;
            while (true)
            {
                var query = TModel.Prunable(Source<TModel>(db));
                if (last is not null)
                    query = query.Where(After<TModel>(key.Name, key.ClrType, last));
                var chunk = await OrderByKey(query, key.Name, key.ClrType).Take(chunkSize).ToListAsync(ct).ConfigureAwait(false);
                if (chunk.Count == 0)
                    break;
                foreach (var model in chunk)
                {
                    try
                    {
                        await model.PruningAsync(ct).ConfigureAwait(false);
                        // prune(): forceDelete() for a soft-deletable model, else delete(), each with its model events.
                        using (model is ISoftDeletes ? SoftDeleteFlags.Force(model) : null)
                        {
                            db.Remove(model);
                            await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        }
                        total++;
                    }
                    catch (Exception error) when (error is not OperationCanceledException && Report(services, error))
                    {
                        // Laravel's pruneAll reports the error and goes on with the next model; only the models
                        // pruned count. The failed one leaves the change tracker so the next save does not retry it.
                        db.Entry(model).State = EntityState.Detached;
                    }
                }
                await pruned(total).ConfigureAwait(false);
                last = db.Entry(chunk[^1]).Property(key.Name).CurrentValue;
                db.ChangeTracker.Clear();
                if (chunk.Count < chunkSize)
                    break;
            }
            return total;
        }
    }

    // Laravel reports through the exception handler, or rethrows when there is none: here the log.
    private static bool Report(IServiceProvider services, Exception error)
    {
        if (services.GetService<ILoggerFactory>() is not { } loggers)
            return false;
        loggers.CreateLogger("LaraNet.Data.Eloquent.Prunable").LogError(error, "A model could not be pruned: {Message}", error.Message);
        return true;
    }

    private static class MassPruner<TContext, TModel> where TContext : DbContext where TModel : class, IMassPrunable<TModel>
    {
        public static async Task<int> CountAsync(IServiceProvider services, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TContext>();
            return await TModel.Prunable(Source<TModel>(db)).CountAsync(ct).ConfigureAwait(false);
        }

        // Laravel's MassPrunable::pruneAll: DELETE ... LIMIT chunk until nothing is deleted.
        public static async Task<int> PruneAsync(IServiceProvider services, int chunkSize, Func<int, ValueTask> pruned, CancellationToken ct)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TContext>();
            var key = ModelQueryExtensions.KeyProperty(db.Model.FindEntityType(typeof(TModel))
                ?? throw new InvalidOperationException($"{typeof(TModel).Name} is not an entity type of {typeof(TContext).Name}."));
            var total = 0;
            int count;
            do
            {
                // DELETE ... WHERE key IN (SELECT key ... LIMIT chunk): a portable form of Laravel's DELETE ... LIMIT.
                var chunk = TModel.Prunable(Source<TModel>(db)).Take(chunkSize).Select(Key<TModel>(key.Name, key.ClrType));
                count = await Source<TModel>(db).Where(KeyIn<TModel>(key.Name, key.ClrType, chunk)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                total += count;
                if (count > 0)
                    await pruned(total).ConfigureAwait(false);
            }
            while (count > 0);
            return total;
        }
    }

    // e => EF.Property<object>(e, key) as the key's type: built once per chunk, not on a hot path.
    private static Expression Property(ParameterExpression parameter, string name, Type type)
        => Expression.Call(typeof(EF), nameof(EF.Property), [type], parameter, Expression.Constant(name));

    private static Expression<Func<T, bool>> After<T>(string name, Type type, object last)
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        var property = Property(parameter, name, type);
        var value = CursorValues.Parameter(last, type);
        Expression body = type == typeof(string)
            ? Expression.GreaterThan(Expression.Call(typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!, property, value), Expression.Constant(0))
            : Expression.GreaterThan(property, value);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    private static IQueryable<T> OrderByKey<T>(IQueryable<T> query, string name, Type type)
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        var key = Expression.Lambda(Property(parameter, name, type), parameter);
        return query.Provider.CreateQuery<T>(Expression.Call(typeof(Queryable), nameof(Queryable.OrderBy), [typeof(T), type], query.Expression, Expression.Quote(key)));
    }

    private static Expression<Func<T, object>> Key<T>(string name, Type type)
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        return Expression.Lambda<Func<T, object>>(Expression.Convert(Property(parameter, name, type), typeof(object)), parameter);
    }

    private static Expression<Func<T, bool>> KeyIn<T>(string name, Type type, IQueryable<object> keys)
    {
        var parameter = Expression.Parameter(typeof(T), "e");
        var property = Expression.Convert(Property(parameter, name, type), typeof(object));
        var contains = Expression.Call(typeof(Queryable), nameof(Queryable.Contains), [typeof(object)], keys.Expression, property);
        return Expression.Lambda<Func<T, bool>>(contains, parameter);
    }

    private sealed class PruneCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var all = Services.GetServices<PrunableModel>().ToList();
            var models = OptionValues("model").Where(static m => !string.IsNullOrEmpty(m)).Select(static m => m!).ToList();
            var except = OptionValues("except").Where(static m => !string.IsNullOrEmpty(m)).Select(static m => m!).ToList();
            if (models.Count > 0 && except.Count > 0)
            {
                Components.Error("The --models and --except options cannot be combined.");
                return Failure;
            }
            if (OptionValues("path").Any(static p => !string.IsNullOrEmpty(p)))
                Components.Warn("The --path option is ignored: prunable models are the ones registered with AddPrunable and AddMassPrunable.");
            // Laravel's models(): --model lists the models in the order given, each named as given; a name that is not
            // a registered prunable model has nothing to prune. Without --model, every registered model but --except.
            var selected = models.Count > 0
                ? models.Select(name => (Name: name, Model: all.LastOrDefault(m => m.Matches(name)))).ToList()
                : all.Where(m => !except.Any(m.Matches)).Select(static m => (m.Name, Model: (PrunableModel?)m)).ToList();
            if (selected.Count == 0)
            {
                Components.Info("No prunable models found.");
                return Success;
            }
            if (Flag("pretend"))
            {
                foreach (var (name, model) in selected)
                {
                    var count = model is null ? 0 : await model.CountAsync(Services, CancellationToken).ConfigureAwait(false);
                    Components.Info(count == 0 ? $"No prunable [{name}] records found." : $"{count} [{name}] records will be pruned.");
                }
                return Success;
            }
            var events = Services.GetService<EventDispatcher>();
            var names = selected.Select(static m => m.Name).ToList();
            if (events is not null)
                await events.DispatchAsync(new ModelPruningStarting(names), Services, CancellationToken).ConfigureAwait(false);
            var chunk = int.TryParse(Option("chunk"), out var size) && size > 0 ? size : 1000;
            foreach (var (name, model) in selected)
            {
                var announced = false;
                var total = model is null ? 0 : await model.PruneAsync(Services, model.ChunkSize ?? chunk, async count =>
                {
                    if (!announced)
                    {
                        announced = true;
                        Components.Info($"Pruning [{name}] records.");
                    }
                    Components.TwoColumnDetail(name, $"{count} records");
                    if (events is not null)
                        await events.DispatchAsync(new ModelsPruned(name, count), Services, CancellationToken).ConfigureAwait(false);
                }, CancellationToken).ConfigureAwait(false);
                if (total == 0)
                    Components.Info($"No prunable [{name}] records found.");
            }
            if (events is not null)
                await events.DispatchAsync(new ModelPruningFinished(names), Services, CancellationToken).ConfigureAwait(false);
            return Success;
        }
    }
}
