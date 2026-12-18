using LaraNet.Core.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data.Eloquent;

/// <summary>
/// Route model binding over EF Core (M23): <c>{post}</c> finds the model by primary key, <c>{post:slug}</c> by the
/// named property or column, with the entity's query filters, so a soft-deleted model is a 404. A route marked
/// <c>.WithTrashed()</c> also finds soft-deleted models; no other route does.
/// </summary>
public sealed class EfRouteModelBinder<TContext, TModel, TKey>(TContext db)
    : IRouteModelBinder<TModel, TKey>, IKeyedRouteModelBinder<TModel, TKey>, ITrashedRouteModelBinder<TModel, TKey>
    where TContext : DbContext
    where TModel : class
{
    /// <inheritdoc/>
    public async ValueTask<TModel?> BindAsync(TKey key, CancellationToken ct = default)
        => await Find(db.Set<TModel>(), key, null).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async ValueTask<TModel?> BindAsync(TKey key, string field, CancellationToken ct = default)
        => await Find(db.Set<TModel>(), key, field).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async ValueTask<TModel?> BindTrashedAsync(TKey key, string? field = null, CancellationToken ct = default)
        => await Find(SoftDeletes.Lift<TModel>(db.Set<TModel>()), key, field).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private IQueryable<TModel> Find(IQueryable<TModel> query, TKey key, string? field)
    {
        var entity = db.Model.FindEntityType(typeof(TModel))
                     ?? throw new InvalidOperationException($"{typeof(TModel).Name} is not an entity type of {typeof(TContext).Name}.");
        var property = field is null ? ModelQueryExtensions.KeyProperty(entity) : Property(entity, field);
        // A route value that cannot be the property's type matches nothing: a 404.
        return ModelQueryExtensions.TryKey(key, property.ClrType, out var value)
            ? query.Where(ModelQueryExtensions.KeyEquals<TModel>(property, value))
            : query.Where(static _ => false);
    }

    // {post:slug}: the property named slug (any case) or mapped to the column slug. The field comes from the route
    // definition, never from the request.
    private static IProperty Property(IEntityType entity, string field)
    {
        foreach (var property in entity.GetProperties())
        {
            if (string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.GetColumnName(), field, StringComparison.Ordinal))
                return property;
        }
        throw new InvalidOperationException($"{entity.ClrType.Name} has no property or column '{field}' to bind the route by.");
    }
}

/// <summary>Registers <see cref="EfRouteModelBinder{TContext, TModel, TKey}"/>.</summary>
public static class EfRouteModelBinderServiceCollectionExtensions
{
    /// <summary>
    /// Binds <typeparamref name="TModel"/> route parameters through <typeparamref name="TContext"/>, by key and by
    /// field, with <c>.WithTrashed()</c> support (Laravel's implicit binding).
    /// </summary>
    public static IServiceCollection AddEfRouteModelBinder<TContext, TModel, TKey>(this IServiceCollection services)
        where TContext : DbContext
        where TModel : class
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<EfRouteModelBinder<TContext, TModel, TKey>>();
        services.AddScoped<IRouteModelBinder<TModel, TKey>>(static sp => sp.GetRequiredService<EfRouteModelBinder<TContext, TModel, TKey>>());
        services.AddScoped<IKeyedRouteModelBinder<TModel, TKey>>(static sp => sp.GetRequiredService<EfRouteModelBinder<TContext, TModel, TKey>>());
        return services;
    }
}
