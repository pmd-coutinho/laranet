using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Http;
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

    /// <summary>
    /// The response when <see cref="BindAsync"/> returns null for a non-nullable action parameter, for example
    /// <c>Response.Error("Issue not found.", 404)</c>. Null keeps the default plain-text 404.
    /// The dispatcher freezes the response, so returning a cached instance is safe.
    /// </summary>
    Response? NotFoundResponse => null;
}

public static class RouteModelBindingExtensions
{
    /// <summary>
    /// Registers a scoped compile-time route model binder for <typeparamref name="TModel"/> keyed by <typeparamref name="TKey"/>.
    /// </summary>
    public static IServiceCollection AddRouteModelBinder<TModel, TKey, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBinder>(this IServiceCollection services)
        where TModel : class
        where TBinder : class, IRouteModelBinder<TModel, TKey>
    {
        return services.AddScoped<IRouteModelBinder<TModel, TKey>, TBinder>();
    }
}
