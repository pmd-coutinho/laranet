using LaraNet.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LaraNet.Core.Encryption;

/// <summary>Registers Laravel's encrypter (<c>EncryptionServiceProvider</c>).</summary>
public static class EncryptionServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="Encrypter"/> for the application key: <c>app.key</c>, <c>app.previous_keys</c> and
    /// <c>app.cipher</c> from the configuration (M22), else <c>APP_KEY</c> and <c>APP_PREVIOUS_KEYS</c>, with
    /// <c>AES-256-CBC</c>. Also registers the <see cref="AppKey"/>, so <c>Application.Build</c> refuses to start without
    /// <c>APP_KEY</c> outside local, development and testing, and checks the key's form and length at startup.
    /// </summary>
    public static IServiceCollection AddEncryption(this IServiceCollection services, string? cipher = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddAppKey();
        services.TryAddSingleton(sp =>
        {
            var config = sp.GetService<ConfigRepository>();
            var name = cipher ?? (config?.Get("app.cipher") as string is { Length: > 0 } configured ? configured : "AES-256-CBC");
            var key = sp.GetRequiredService<AppKey>();
            if (key.IsEphemeral)
            {
                // A random key per process, sized for the cipher (a development environment only; see AppKeyStartup).
                var bytes = Encrypter.GenerateKey(name);
                return new Encrypter(bytes, name);
            }
            return Encrypter.FromAppKey(key.Current, key.Previous, name);
        });
        return services;
    }
}

/// <summary>The startup check <c>Application.Build</c> runs when an <see cref="Encrypter"/> is registered.</summary>
internal static class EncryptionStartup
{
    /// <summary>
    /// Builds the registered encrypter, so a key without <c>base64:</c>, of the wrong length for the cipher, or an
    /// unknown cipher fails the build (<see cref="InvalidOperationException"/>) instead of the first request.
    /// </summary>
    public static void Validate(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        try
        {
            _ = services.GetService<Encrypter>();
        }
        catch (ArgumentException error)
        {
            throw new InvalidOperationException("The application's encryption key is not usable: " + error.Message, error);
        }
    }
}
