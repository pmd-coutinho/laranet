using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Routing;

/// <summary>
/// Resolves a domain model using an explicit route binding field (for example <c>{post:slug}</c> or
/// <c>Parameters = ["comments=comment:slug"]</c>). Implemented alongside or instead of <see cref="IRouteModelBinder{TModel, TKey}"/>
/// when a model can be looked up by more than one column.
/// </summary>
public interface IKeyedRouteModelBinder<TModel, in TKey>
    where TModel : class
{
    ValueTask<TModel?> BindAsync(TKey key, string field, CancellationToken ct = default);

    Response? NotFoundResponse => null;
}

/// <summary>
/// Resolves a child domain model scoped to an already-bound parent model (Laravel's scoped route bindings,
/// <c>->scopeBindings()</c> or implicit scoping when a child route parameter declares a custom key such as
/// <c>/users/{user}/posts/{post:slug}</c>). Returning <see langword="null"/> produces 404 (or the route's
/// <c>Missing</c> callback).
/// </summary>
public interface IScopedRouteModelBinder<in TParent, TChild, in TKey>
    where TParent : class
    where TChild : class
{
    ValueTask<TChild?> BindAsync(TParent parent, TKey key, string? field, CancellationToken ct = default);

    Response? NotFoundResponse => null;
}

/// <summary>
/// Optional hook for route model binders that support soft-deleted records (M23 soft deletes).
/// When a route is marked with <c>.WithTrashed()</c>, the generated dispatcher calls
/// <see cref="BindTrashedAsync"/> if the registered binder implements this interface.
/// </summary>
public interface ITrashedRouteModelBinder<TModel, in TKey>
    where TModel : class
{
    ValueTask<TModel?> BindTrashedAsync(TKey key, string? field = null, CancellationToken ct = default);
}

/// <summary>
/// Extension methods for registering keyed, scoped and trashed route model binders, and runtime helpers
/// called by generated dispatchers and route-level <c>Can</c> middleware.
/// </summary>
public static class RouteBinding
{
    /// <summary>True when the current route was configured with <c>.WithTrashed()</c>.</summary>
    public static bool AllowsTrashedBindings(this Request request)
        => request.CurrentRoute?.AllowsTrashedBindings == true;

    /// <summary>The name of the current matched route, or <see langword="null"/> if unnamed or unmatched.</summary>
    public static string? CurrentRouteName(this Request request)
        => request.CurrentRoute?.Name;

    /// <summary>Registers a keyed route model binder (<c>{model:field}</c>).</summary>
    public static IServiceCollection AddKeyedRouteModelBinder<TModel, TKey, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBinder>(this IServiceCollection services)
        where TModel : class
        where TBinder : class, IKeyedRouteModelBinder<TModel, TKey>
        => services.AddScoped<IKeyedRouteModelBinder<TModel, TKey>, TBinder>();

    /// <summary>Registers a scoped parent-child route model binder.</summary>
    public static IServiceCollection AddScopedRouteModelBinder<TParent, TChild, TKey, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBinder>(this IServiceCollection services)
        where TParent : class
        where TChild : class
        where TBinder : class, IScopedRouteModelBinder<TParent, TChild, TKey>
        => services.AddScoped<IScopedRouteModelBinder<TParent, TChild, TKey>, TBinder>();

    public static async ValueTask<(TModel?, Response?)> BindAsync<TModel,TKey>(Request request, TKey key, string name)
        where TModel : class
    {
        var field = request.CurrentRoute?.GetBindingField(name);
        if (field != null)
        {
            var keyed = request.Services.GetRequiredService<IKeyedRouteModelBinder<TModel,TKey>>();
            var value = keyed is ITrashedRouteModelBinder<TModel,TKey> hook && request.AllowsTrashedBindings()
                ? await hook.BindTrashedAsync(key, field, request.Aborted)
                : await keyed.BindAsync(key, field, request.Aborted);
            return (value, value == null ? keyed.NotFoundResponse?.Freeze() : null);
        }
        var binder = request.Services.GetRequiredService<IRouteModelBinder<TModel,TKey>>();
        var model = binder is ITrashedRouteModelBinder<TModel,TKey> trashed && request.AllowsTrashedBindings()
            ? await trashed.BindTrashedAsync(key, null, request.Aborted)
            : await binder.BindAsync(key, request.Aborted);
        return (model, model == null ? binder.NotFoundResponse?.Freeze() : null);
    }

    public static async ValueTask<(TChild?, Response?)> ResolveChildAsync<TParent,TChild,TKey>(
        TParent? parent, Request request, TKey key, string name, bool forceScope = false) where TParent : class where TChild : class
    {
        if (!forceScope && request.CurrentRoute?.ScopeBindingsEnabled != true)
            return await BindAsync<TChild,TKey>(request, key, name);
        if (parent == null) return (null, null);
        var binder = request.Services.GetRequiredService<IScopedRouteModelBinder<TParent,TChild,TKey>>();
        var model = await binder.BindAsync(parent, key, request.CurrentRoute?.GetBindingField(name), request.Aborted);
        return (model, model == null ? binder.NotFoundResponse?.Freeze() : null);
    }

    /// <summary>
    /// Resolves a missing-model response: invokes the route's <c>.Missing(...)</c> callback when set,
    /// otherwise falls back to the binder's <c>NotFoundResponse</c> or the default 404.
    /// </summary>
    public static ValueTask<Response> MissingResponseAsync(Request request, Response? binderNotFound = null)
    {
        if (request.CurrentRoute?.MissingHandler is { } missing)
            return missing(request);

        return ValueTask.FromResult(binderNotFound ?? Response.NotFound());
    }

    /// <summary>
    /// AOT-clean enum route parameter parser. Accepts defined enum names (case-insensitive) or defined
    /// underlying numeric values, rejecting undefined numbers just as Laravel rejects invalid backed enum values (404).
    /// </summary>
    public static bool TryBindEnum<TEnum>(ReadOnlySpan<char> value, out TEnum result)
        where TEnum : struct, Enum
    {
        if (value.IsEmpty || value[0] == '+' || value.StartsWith("-0") || (value.Length > 1 && value[0] == '0') ||
            value.Contains(',') || value.Trim().Length != value.Length)
        {
            result = default;
            return false;
        }

        if (Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            result = parsed;
            return true;
        }

        result = default;
        return false;
    }

    // A generated dispatcher invokes fluent policies on the actual model, after scoped lookup.
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static Response? AuthorizeBound(Request request, string parameter, object? model)
    {
        if (request.PendingPolicies == null) return null;
        foreach (var (name, check) in request.PendingPolicies)
            if (string.Equals(name, parameter, StringComparison.OrdinalIgnoreCase) && check(model) is { } denied)
                return denied;
        return null;
    }

    /// <summary>
    /// Middleware factory for <c>.Can&lt;TUser, TResource&gt;(ability, resourceParam)</c> on routes and groups.
    /// Resolves the resource via its route model binder (or string/int route param) and checks
    /// <see cref="IResourcePolicy{TUser, TResource}"/>.
    /// </summary>
    internal static Func<IServiceProvider, IMiddleware> CanMiddleware<TUser, TResource>(string ability, string resourceParam)
        where TUser : class
        where TResource : class
        => MiddlewareFactory.Tag(_ => new RouteCanMiddleware<TUser, TResource>(ability, resourceParam), typeof(RouteCanMiddleware<TUser, TResource>));

    private sealed class RouteCanMiddleware<TUser, TResource>(string ability, string resourceParam) : IMiddleware, Http.Middleware.IAuthorizesRequests
        where TUser : class
        where TResource : class
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            if (!RouteAuthorization.TryGetUser<TUser>(request, $"Can(\"{ability}\", \"{resourceParam}\")", out var user))
                return RouteAuthorization.Unauthenticated(request.Services, request);

            var rawValue = request.RouteParam(resourceParam);
            if (rawValue is null)
                return await MissingResponseAsync(request).ConfigureAwait(false);

            var services = request.Services;
            if (request.CurrentRoute?.HasModel(resourceParam, typeof(TResource)) == true)
            {
                (request.PendingPolicies ??= []).Add((resourceParam, model =>
                {
                    if (model is not TResource bound) return Response.NotFound();
                    var result = RouteAuthorization.Authorize(services, services.GetRequiredService<IResourcePolicy<TUser, TResource>>(), user, bound, ability);
                    return result.IsAllowed ? null : RouteAuthorization.Denied(services, request, result);
                }));
                try { return await next(request).ConfigureAwait(false); }
                finally { request.PendingPolicies.RemoveAt(request.PendingPolicies.Count - 1); }
            }

            // A hand-written handler has no generated parent binding to authorize against.
            if (request.CurrentRoute?.ScopeBindingsEnabled == true)
                return await MissingResponseAsync(request).ConfigureAwait(false);
            (TResource? resource, Response? missing) result;
            if (request.CurrentRoute?.GetBindingField(resourceParam) != null ||
                services.GetService<IRouteModelBinder<TResource,string>>() != null)
                result = await BindAsync<TResource,string>(request, rawValue, resourceParam);
            else if (int.TryParse(rawValue, out var id) && services.GetService<IRouteModelBinder<TResource,int>>() != null)
                result = await BindAsync<TResource,int>(request, id, resourceParam);
            else if (long.TryParse(rawValue, out var number) && services.GetService<IRouteModelBinder<TResource,long>>() != null)
                result = await BindAsync<TResource,long>(request, number, resourceParam);
            else if (Guid.TryParse(rawValue, out var guid) && services.GetService<IRouteModelBinder<TResource,Guid>>() != null)
                result = await BindAsync<TResource,Guid>(request, guid, resourceParam);
            else return await MissingResponseAsync(request);

            if (result.resource is not { } resource)
                return await MissingResponseAsync(request, result.missing);

            var policy = request.Services.GetRequiredService<IResourcePolicy<TUser, TResource>>();
            var decision = RouteAuthorization.Authorize(request.Services, policy, user, resource, ability);
            if (!decision.IsAllowed)
                return RouteAuthorization.Denied(request.Services, request, decision);

            return await next(request).ConfigureAwait(false);
        }
    }
}
