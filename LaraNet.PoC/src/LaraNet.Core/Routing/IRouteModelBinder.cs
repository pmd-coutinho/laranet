using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

/// <summary>
/// Resolves a domain model from a typed route parameter during compile-time Route Model Binding.
/// Returning <see langword="null"/> causes the generated dispatcher to short-circuit with 404 Not Found
/// (unless the controller action parameter is explicitly nullable).
/// </summary>
public interface IRouteModelBinder<TModel, in TKey>
    where TModel : class
{
    ValueTask<TModel?> BindAsync(TKey key, CancellationToken ct = default);
}

public static class RouteModelBindingExtensions
{
    /// <summary>
    /// Registers a scoped compile-time route model binder for <typeparamref name="TModel"/> keyed by <typeparamref name="TKey"/>.
    /// </summary>
    public static IServiceCollection AddRouteModelBinder<TModel, TKey, TBinder>(this IServiceCollection services)
        where TModel : class
        where TBinder : class, IRouteModelBinder<TModel, TKey>
    {
        return services.AddScoped<IRouteModelBinder<TModel, TKey>, TBinder>();
    }
}
