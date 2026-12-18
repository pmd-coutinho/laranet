using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Auth;

/// <summary>
/// Laravel-inspired resource policy for a specific (user, resource, ability) check.
/// Implementations should be stateless, zero-reflection, and directly unit-testable.
/// </summary>
public interface IResourcePolicy<in TUser, in TResource>
{
    PolicyResult Authorize(TUser user, TResource resource, string ability);

    /// <summary>
    /// M24: an ability without a model instance, such as <c>create</c> (Laravel's <c>Gate::allows('create', Post::class)</c>).
    /// Null, the default, means the policy has no answer and a gate ability of the same name may answer.
    /// </summary>
    PolicyResult? Authorize(TUser user, string ability) => null;
}

/// <summary>
/// Dispatches policy checks to the registered <see cref="IResourcePolicy{TUser, TResource}"/>
/// using the current request's DI scope (zero reflection, no ambient static state).
/// </summary>
public interface IAuthorizer
{
    PolicyResult Authorize<TUser, TResource>(TUser user, TResource resource, string ability);
}

public sealed class ServiceProviderAuthorizer(IServiceProvider services) : IAuthorizer
{
    public PolicyResult Authorize<TUser, TResource>(TUser user, TResource resource, string ability)
    {
        var policy = services.GetRequiredService<IResourcePolicy<TUser, TResource>>();
        return RouteAuthorization.Authorize(services, policy, user, resource, ability);
    }
}

public static class AuthServiceCollectionExtensions
{
    public static IServiceCollection AddAuthorizer(this IServiceCollection services)
    {
        services.AddScoped<IAuthorizer, ServiceProviderAuthorizer>();
        return services;
    }

    /// <summary>
    /// Adds <c>WWW-Authenticate: <paramref name="scheme"/></c> to the 401 that <c>[CurrentUser]</c>, <c>[Can]</c> and
    /// <c>request.Unauthenticated()</c> return. Keeps the default JSON body and denial responses.
    /// </summary>
    public static IServiceCollection AddAuthenticationChallenge(this IServiceCollection services, string scheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        services.AddSingleton<IAuthorizationResponses>(new DefaultAuthorizationResponses(scheme));
        return services;
    }

    public static IServiceCollection AddPolicy<TUser, TResource, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPolicy>(this IServiceCollection services)
        where TPolicy : class, IResourcePolicy<TUser, TResource>
    {
        services.AddSingleton<IResourcePolicy<TUser, TResource>, TPolicy>();
        // M25: lets a string can:update,post middleware reach this policy from the bound model's runtime type.
        services.AddSingleton(new PolicyRegistration(typeof(TResource), static (sp, gate, user, ability, model)
            => gate.Inspect(sp, user, ability, (TResource)model),
            static (sp, gate, user, ability) => gate.InspectFor<TResource>(sp, user, ability)));
        return services;
    }
}
