using System.Collections.Concurrent;
using System.ComponentModel;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Binds an action parameter to the authenticated user that middleware stored with
/// <see cref="AuthRequestExtensions.SetUser{TUser}"/>. When there is no user, the generated dispatcher
/// answers 401 before it reads the body or resolves any service, so a route mapped without its
/// authentication middleware fails closed. Declare the parameter nullable (<c>User? user</c>) to
/// receive <see langword="null"/> for anonymous requests instead.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class CurrentUserAttribute : Attribute;

/// <summary>
/// Declares that the current user must be allowed <paramref name="ability"/> on the action parameter named
/// <paramref name="resource"/> (use <c>nameof(issue)</c>). The generated dispatcher binds every parameter,
/// asks the registered <see cref="IResourcePolicy{TUser, TResource}"/> and returns the denial response
/// without calling the action. With no user it answers 401 first, like a non-nullable <see cref="CurrentUserAttribute"/>.
/// Several attributes run in declaration order.
/// </summary>
/// <typeparam name="TUser">The user type that authentication middleware passes to <c>SetUser</c>.</typeparam>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class CanAttribute<TUser>(string ability, string resource) : Attribute
    where TUser : class
{
    /// <summary>The ability passed to the policy, for example <c>"update"</c>.</summary>
    public string Ability { get; } = ability;

    /// <summary>The name of the action parameter the policy authorizes.</summary>
    public string Resource { get; } = resource;
}

/// <summary>
/// Shapes the responses that <see cref="CurrentUserAttribute"/> and <see cref="CanAttribute{TUser}"/> return.
/// Register one as a singleton to replace the defaults: a 401 <c>{"error":"Authentication required."}</c>
/// and, for a denial, <c>{"error":"reason"}</c> with the policy's status code.
/// </summary>
public interface IAuthorizationResponses
{
    /// <summary>The response when an action needs a user and the request has none.</summary>
    Response Unauthenticated(Request request);

    /// <summary>The response when a policy denies the request. <paramref name="decision"/> is never allowed.</summary>
    Response Denied(Request request, PolicyResult decision);
}

/// <summary>
/// The default <see cref="IAuthorizationResponses"/>: JSON errors in the shape of <see cref="Response.Error"/>.
/// Register one with a challenge scheme through <see cref="AuthServiceCollectionExtensions.AddAuthenticationChallenge"/>
/// to add <c>WWW-Authenticate</c> to the 401.
/// </summary>
public sealed class DefaultAuthorizationResponses : IAuthorizationResponses
{
    /// <summary>The shared instance used when no <see cref="IAuthorizationResponses"/> is registered: a 401 without a challenge.</summary>
    public static readonly DefaultAuthorizationResponses Instance = new();

    private const int MaxCachedDenials = 256;
    private static readonly ConcurrentDictionary<(int StatusCode, string Reason), Response> Denials = new();
    private static int _cachedDenials;

    private readonly Response _unauthenticated;

    /// <summary>
    /// Creates the default responses. With a <paramref name="challengeScheme"/> such as <c>"Bearer"</c>, the 401 also
    /// carries <c>WWW-Authenticate: Bearer</c>.
    /// </summary>
    public DefaultAuthorizationResponses(string? challengeScheme = null)
    {
        var response = Response.Error("Authentication required.", 401);
        if (!string.IsNullOrWhiteSpace(challengeScheme))
            response = response.WithHeader("WWW-Authenticate", challengeScheme);
        _unauthenticated = response.Freeze();
    }

    /// <summary>401 <c>{"error":"Authentication required."}</c>, with <c>WWW-Authenticate</c> when a scheme was given.</summary>
    public Response Unauthenticated(Request request) => _unauthenticated;

    /// <summary>
    /// <c>{"error":"reason"}</c> with the decision's status code, or 403 when that is not an error status (a denial
    /// must never look like success). Responses are frozen and cached per status and reason (up to 256), so a policy
    /// that returns constant reasons allocates nothing on a denial.
    /// </summary>
    public Response Denied(Request request, PolicyResult decision)
    {
        var status = decision.StatusCode is >= 400 and <= 599 ? decision.StatusCode : 403;
        // M24: a denial without a message reads as Laravel renders it: "This action is unauthorized.", or the status
        // text when a status was set (denyAsNotFound() is "Not Found").
        var key = (status, decision.Reason ?? (decision.HasStatus ? HttpStatusText.For(status) : AuthorizationException.DefaultMessage));
        if (Denials.TryGetValue(key, out var cached))
            return cached;

        var response = Response.Error(key.Item2, status).Freeze();
        // A counter, not Denials.Count, which takes every bucket lock once the cache is full.
        if (Volatile.Read(ref _cachedDenials) < MaxCachedDenials && Denials.TryAdd(key, response))
            Interlocked.Increment(ref _cachedDenials);
        return response;
    }
}

/// <summary>
/// Emitted by LaraNet.Generators on a dispatcher whose action needs a user ([CurrentUser] or [Can]) and has no
/// [Middleware&lt;T&gt;] of its own. <c>ApplicationBuilder.Build</c> rejects the route when no group or global
/// middleware runs before it either, because then nothing can call <c>SetUser</c> and every request would get 401.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class RequiresAuthenticatedUserAttribute(string action) : Attribute
{
    /// <summary>The controller action, for example <c>IssueController.Update</c>.</summary>
    public string Action { get; } = action;
}

/// <summary>
/// Runtime support for <see cref="CurrentUserAttribute"/> and <see cref="CanAttribute{TUser}"/>. Called by generated dispatchers.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class RouteAuthorization
{
    /// <summary>
    /// Reads the current user. Returns false when the request has none. Throws when it has a user of another type,
    /// which is a mismatch between the action and the authentication middleware, not an anonymous request.
    /// </summary>
    public static bool TryGetUser<TUser>(Request request, string action, out TUser user)
        where TUser : class
    {
        var found = FindUser<TUser>(request, action);
        user = found!;
        return found is not null;
    }

    /// <summary>The current user, or <see langword="null"/> when the request has none. Throws on a type mismatch.</summary>
    public static TUser? FindUser<TUser>(Request request, string action)
        where TUser : class
    {
        var value = request.GetItem<object>(AuthRequestExtensions.UserItemKey);
        if (value is null or TUser)
            return (TUser?)value;

        throw new InvalidOperationException(
            $"{action} asks for the current user as {typeof(TUser).Name}, but the request's user is a {value.GetType().Name}. " +
            $"Change the [CurrentUser] parameter or the TUser of [Can<TUser>] to {value.GetType().Name}, " +
            "or pass the expected type to request.SetUser in the authentication middleware.");
    }

    /// <summary>
    /// M24: the one authorization path of a policy check. With a <see cref="Gate"/> registered, its before and after
    /// hooks run around the policy (Laravel's <c>Gate::before</c> applies to policies); without one, the policy answers.
    /// </summary>
    public static PolicyResult Authorize<TUser, TResource>(IServiceProvider services, IResourcePolicy<TUser, TResource> policy,
        TUser user, TResource resource, string ability)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return services.GetService<Gate>() is { } gate
            ? gate.InspectPolicy(services, user, ability, resource, policy)
            : policy.Authorize(user, resource, ability);
    }

    /// <summary>The registered <see cref="IAuthorizationResponses"/>'s 401, or the default.</summary>
    public static Response Unauthenticated(IServiceProvider services, Request request)
        => Responses(services).Unauthenticated(request);

    /// <summary>The registered <see cref="IAuthorizationResponses"/>'s denial, or the default.</summary>
    public static Response Denied(IServiceProvider services, Request request, PolicyResult decision)
        => Responses(services).Denied(request, decision);

    private static IAuthorizationResponses Responses(IServiceProvider services)
        => services.GetService<IAuthorizationResponses>() ?? DefaultAuthorizationResponses.Instance;
}
