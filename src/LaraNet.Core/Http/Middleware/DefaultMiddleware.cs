using System.Globalization;
using LaraNet.Core.Auth;
using LaraNet.Core.Cache;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Http.Middleware;

/// <summary>
/// Laravel 12's defaults (<c>Foundation\Configuration\Middleware::defaultAliases</c>, the <c>web</c> and <c>api</c>
/// groups, <c>Foundation\Http\Kernel::$middlewarePriority</c>) mapped to LaraNet's middleware.
/// </summary>
internal static class DefaultMiddleware
{
    public static void Configure(MiddlewareCatalog catalog)
    {
        catalog
            .Alias("auth", static p => Tagged(Requires.Auth(Guards(p)), typeof(Authenticate)))
            .Alias("auth.basic", static p => Tagged(Requires.Basic(At(p, 0), At(p, 1) ?? "email"), typeof(AuthenticateWithBasicAuth)))
            .Alias("auth.session", static _ => Tagged(Requires.Session(), typeof(AuthenticateSessionPassword)))
            .Alias("cache.headers", static p => SetCacheHeaders.Using(p.Length == 0 ? null : p[0]))
            .Alias("can", static p => p.Length == 0
                ? throw new InvalidOperationException("The can middleware needs an ability: can:update,post.")
                : p.Length == 1 ? Requires.Can(p[0]) : Requires.Can(p[0], p[1..]))
            .Alias("guest", static p => Tagged(Requires.Guest(Guards(p)), typeof(RedirectIfAuthenticated)))
            .Alias("password.confirm", static p => Tagged(Requires.PasswordConfirm(At(p, 0), At(p, 1) is { } seconds ? int.Parse(seconds, CultureInfo.InvariantCulture) : null), typeof(RequirePassword)))
            .Alias("precognitive", static _ => Precognitive)
            .Alias("signed", static p => Tagged(p.Length > 0 && p[0] == "relative" ? Requires.Signed(true, p[1..]) : Requires.Signed(false, p), typeof(ValidateSignature)))
            .Alias("throttle", static p => Throttle.FromParameters(p))
            .Alias("verified", static p => Tagged(Requires.Verified(At(p, 0)), typeof(EnsureEmailIsVerified)))
            // Sanctum's aliases, which its documentation asks applications to register.
            .Alias("abilities", static p => Tagged(Requires.Abilities(p), typeof(CheckAbilities)))
            .Alias("ability", static p => Tagged(Requires.Ability(p), typeof(CheckAbilities)))
            // LaraNet's web group (RenderWebErrors stands where Laravel's exception handler renders pages).
            .Group("web", WebRoutes.WebGroupFactories())
            .Group("api", Array.Empty<Func<IServiceProvider, IMiddleware>>())
            .SetPriority(
                typeof(HandlePrecognitiveRequests),
                typeof(StartSession),
                typeof(IAuthenticatesRequests),
                typeof(ThrottleRequests),
                typeof(IAuthenticatesSessions),
                typeof(IAuthorizesRequests));
    }

    private static readonly Func<IServiceProvider, IMiddleware> Precognitive = MiddlewareFactory.Tag(
        static sp => sp.GetService<HandlePrecognitiveRequests>() ?? HandlePrecognitiveRequests.Instance, typeof(HandlePrecognitiveRequests));

    private static Func<IServiceProvider, IMiddleware> Tagged(Func<IServiceProvider, IMiddleware> factory, Type type)
        => MiddlewareFactory.Tag(factory, type);

    // auth: and guest: name the default guard with an empty parameter, as AuthManager::guard('') does.
    private static string[] Guards(string[] parameters)
        => Array.IndexOf(parameters, string.Empty) < 0 ? parameters : Array.FindAll(parameters, static g => g.Length > 0);

    // An empty parameter is null, as PHP's middleware treats '' for an optional argument.
    private static string? At(string[] parameters, int index)
        => index < parameters.Length && parameters[index].Length > 0 ? parameters[index] : null;
}
