using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Encryption;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Auth.TwoFactor;

public static class TwoFactorServiceCollectionExtensions
{
    /// <summary>
    /// Registers Fortify-compatible TOTP two-factor authentication (<see cref="TwoFactorOptions"/> and
    /// <see cref="TwoFactorAuthenticationProvider"/>), ensuring <see cref="Encrypter"/> and <see cref="AppKey"/> are registered.
    /// </summary>
    public static IServiceCollection AddTwoFactorAuthentication(
        this IServiceCollection services,
        Action<TwoFactorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddEncryption();

        var existing = services.FirstOrDefault(static d => d.ServiceType == typeof(TwoFactorOptions) && d.ImplementationInstance is not null);
        var options = existing?.ImplementationInstance as TwoFactorOptions ?? new TwoFactorOptions();
        configure?.Invoke(options);
        if (existing is null)
            services.AddSingleton(options);

        services.TryAddSingleton<TwoFactorAuthenticationProvider>(static sp => new TwoFactorAuthenticationProvider(
            sp.GetRequiredService<TwoFactorOptions>(),
            sp.GetRequiredService<Encrypter>(),
            sp.GetRequiredService<AppKey>(),
            sp.GetService<CacheManager>(),
            sp.GetService<TimeProvider>()));

        return services;
    }
}
