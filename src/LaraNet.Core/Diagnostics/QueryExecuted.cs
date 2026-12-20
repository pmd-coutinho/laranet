namespace LaraNet.Core.Diagnostics;

/// <summary>A single bound SQL parameter captured by <see cref="QueryExecuted"/>.</summary>
public sealed record QueryParameter(string Name, object? Value, string? DbType = null);

/// <summary>
/// Dispatched when a database command completes or fails (Laravel's <c>Illuminate\Database\Events\QueryExecuted</c>).
/// Only allocated when an <see cref="Events.IEventDispatcher"/> listener is registered.
/// </summary>
public sealed record QueryExecuted(
    string ConnectionName,
    string Sql,
    IReadOnlyList<QueryParameter> Parameters,
    TimeSpan Duration,
    Exception? Exception = null);

/// <summary>
/// Dispatched when an entity instance is materialized by EF Core (supporting Telescope's <c>ModelWatcher</c>
/// hydration counting). Only allocated when a listener is registered.
/// </summary>
public sealed record ModelHydrated(Type ModelType, string ModelName);
