using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Hashing;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Auth;

public static class AuthenticationServiceCollectionExtensions
{
    /// <summary>
    /// Laravel's authentication: <see cref="AuthOptions"/> (guards and providers, configured by
    /// <paramref name="configure"/>), hashing (<c>AddHashing</c>), the app key (<c>APP_KEY</c>), and the <c>auth</c>,
    /// <c>guest</c>, <c>password.confirm</c> and <c>auth.session</c> middleware. On web routes the session guard
    /// replaces <c>ISessionUserProvider</c>: <c>AuthenticateSession</c> restores the default guard's user. The
    /// configuration is checked here: an unknown default guard, provider or driver throws with every problem listed.
    /// </summary>
    public static IServiceCollection AddAuth(this IServiceCollection services, Action<AuthOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = services.FirstOrDefault(static d => d.ServiceType == typeof(AuthOptions))?.ImplementationInstance as AuthOptions;
        if (options is null)
        {
            options = new AuthOptions();
            services.AddSingleton(options);
        }
        configure(options);
        if (options.Problems().ToList() is { Count: > 0 } problems)
            throw new InvalidOperationException("The authentication configuration is invalid:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => "  - " + p)));

        services.AddHashing();
        services.AddAppKey();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(static sp => new SingletonUserProviders(sp.GetRequiredService<AuthOptions>(), sp));
        services.TryAddSingleton<Authenticate>();
        services.TryAddSingleton<RedirectIfAuthenticated>();
        services.TryAddSingleton(AuthenticateSessionPassword.Instance);
        // Phase 2: the Password facade, and Laravel's SendEmailVerificationNotification on Registered (registered for
        // every application, as EventServiceProvider::configureEmailVerification does).
        services.TryAddScoped(static sp => new PasswordBrokerManager(sp));
        services.TryAddScoped(static sp => new GuardCurrentPasswordVerifier(sp));
        services.TryAddScoped<Validation.ICurrentPasswordVerifier>(static sp => sp.GetRequiredService<GuardCurrentPasswordVerifier>());
        services.AddEvents(static events => SendEmailVerificationNotification.Register(events));
        services.TryAddSingleton(static sp => new LoginRateLimiter(sp.GetService<RateLimiter>()
            ?? throw new InvalidOperationException("LoginRateLimiter needs M13's rate limiter: services.AddCache(...).")));
        return services;
    }

    /// <summary>
    /// Sanctum: personal access tokens (<see cref="PersonalAccessTokens"/>, in memory unless an
    /// <see cref="IPersonalAccessTokenStore"/> is registered, such as LaraNet.Data's EF Core table) and the stateful
    /// SPA middleware. Add a guard with <c>o.SanctumGuard()</c> in <c>AddAuth</c>.
    /// </summary>
    public static IServiceCollection AddSanctum(this IServiceCollection services, Action<SanctumOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.FirstOrDefault(static d => d.ServiceType == typeof(AuthOptions))?.ImplementationInstance as AuthOptions;
        if (options is null)
        {
            options = new AuthOptions();
            services.AddSingleton(options);
        }
        configure?.Invoke(options.Sanctum);
        services.TryAddSingleton<IPersonalAccessTokenStore, InMemoryPersonalAccessTokenStore>();
        services.TryAddSingleton(static sp => new PersonalAccessTokens(
            sp.GetRequiredService<IPersonalAccessTokenStore>(), sp.GetRequiredService<AuthOptions>(), sp.GetService<TimeProvider>()));
        services.TryAddSingleton(static sp => new EnsureFrontendRequestsAreStateful(
            sp.GetRequiredService<AuthOptions>(), sp.GetRequiredService<StartSession>(), sp.GetRequiredService<VerifyCsrfToken>()));
        return services;
    }
}
