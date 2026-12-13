using System.Linq.Expressions;

namespace LaraNet.Data;

/// <summary>
/// Composable, strongly typed query specification applied directly to an EF Core <see cref="IQueryable{T}"/>.
/// Keeps direct access to EF Core SQL translation, projections, and change tracking.
/// </summary>
public interface IQueryScope<TEntity>
{
    IQueryable<TEntity> Apply(IQueryable<TEntity> query);
}

public static class QueryScopeExtensions
{
    public static IQueryable<TEntity> Apply<TEntity>(
        this IQueryable<TEntity> query,
        IQueryScope<TEntity> scope)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(scope);
        return scope.Apply(query);
    }

    public static IQueryable<TEntity> Apply<TEntity>(
        this IQueryable<TEntity> query,
        Func<IQueryable<TEntity>, IQueryable<TEntity>> scope)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(scope);
        return scope(query);
    }

    public static IQueryable<TEntity> WhereIf<TEntity>(
        this IQueryable<TEntity> query,
        bool condition,
        Expression<Func<TEntity, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(predicate);
        return condition ? query.Where(predicate) : query;
    }
}
