using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Configuration;

/// <summary>
/// Laravel's <c>app.key</c> and <c>app.previous_keys</c>. Signed URLs and the remember-me cookie's password MAC use the
/// key string itself as the HMAC key, as Laravel does (including a <c>base64:</c> prefix), so a URL Laravel signs with
/// the same <c>APP_KEY</c> verifies here and the reverse. The first key signs; every key verifies, so a rotated key
/// keeps old links working while it is listed in <see cref="Previous"/>.
/// </summary>
public sealed class AppKey
{
    /// <summary>Creates the key set. <paramref name="current"/> must not be empty.</summary>
    public AppKey(string current, IEnumerable<string>? previous = null, bool isEphemeral = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(current);
        Current = current;
        Previous = previous?.Where(static k => !string.IsNullOrEmpty(k)).ToArray() ?? [];
        IsEphemeral = isEphemeral;
        All = [Current, .. Previous];
    }

    /// <summary>The key that signs (<c>APP_KEY</c>).</summary>
    public string Current { get; }

    /// <summary>Older keys that still verify (<c>APP_PREVIOUS_KEYS</c>, comma-separated).</summary>
    public IReadOnlyList<string> Previous { get; }

    /// <summary>The current key, then the previous ones.</summary>
    public IReadOnlyList<string> All { get; }

    /// <summary>
    /// True when no key was configured and a random one was made for this process: signed URLs and remember-me
    /// cookies then stop working when the process restarts. <c>Application.Build</c> refuses such a key outside a
    /// local, development or testing environment (see <see cref="AppKeyStartup"/>), as Laravel throws
    /// <c>MissingAppKeyException</c>; set <c>APP_KEY</c>.
    /// </summary>
    public bool IsEphemeral { get; }

    /// <summary><c>php artisan key:generate</c>'s format: <c>base64:</c> and 32 random bytes.</summary>
    public static string Generate() => "base64:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// M22: <c>app.key</c> and <c>app.previous_keys</c> from the configuration (so a cached configuration carries the key, as
    /// in Laravel), else <see cref="FromEnvironment"/>.
    /// </summary>
    public static AppKey FromConfiguration(ConfigRepository? config)
    {
        if (config?.Get("app.key") is string { Length: > 0 } current)
        {
            var previous = config.Get("app.previous_keys") is IEnumerable<object?> keys ? keys.OfType<string>() : null;
            return new AppKey(current, previous);
        }
        return FromEnvironment();
    }

    /// <summary>The key from <c>APP_KEY</c> and <c>APP_PREVIOUS_KEYS</c>, or a random ephemeral key when <c>APP_KEY</c> is not set.</summary>
    public static AppKey FromEnvironment()
    {
        var current = Environment.GetEnvironmentVariable("APP_KEY");
        var previous = Environment.GetEnvironmentVariable("APP_PREVIOUS_KEYS")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.IsNullOrEmpty(current) ? new AppKey(Generate(), previous, isEphemeral: true) : new AppKey(current, previous);
    }
}

public static class AppKeyServiceCollectionExtensions
{
    /// <summary>
    /// Registers the application key. Without arguments it reads <c>app.key</c>, else <c>APP_KEY</c> and <c>APP_PREVIOUS_KEYS</c> (see
    /// <see cref="AppKey.FromEnvironment"/>). The first registration wins.
    /// </summary>
    public static IServiceCollection AddAppKey(this IServiceCollection services, string? key = null, params string[] previousKeys)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (key is null)
            services.TryAddSingleton(static sp => AppKey.FromConfiguration(sp.GetService<ConfigRepository>()));
        else
            services.TryAddSingleton(new AppKey(key, previousKeys));
        return services;
    }
}

/// <summary>
/// The startup check for <c>APP_KEY</c>, run by <c>Application.Build</c> when an <see cref="AppKey"/> is registered
/// (<c>AddAppKey</c>, <c>AddAuth</c>, <c>AddSignedUrls</c>). Without a configured key the application fails to
/// build, with Laravel's <c>MissingAppKeyException</c> message, unless the environment is local, development or
/// testing; there it logs a warning and runs with a key that changes on every restart.
/// </summary>
public static class AppKeyStartup
{
    /// <summary>The environments that may run with a random key: <c>local</c>, <c>development</c>, <c>dev</c>, <c>testing</c>, <c>test</c>.</summary>
    public static IReadOnlyList<string> DevelopmentEnvironments { get; } = ["local", "development", "dev", "testing", "test"];

    /// <summary>
    /// The environment name: the <c>APP_ENV</c> environment variable, then <c>APP_ENV</c> in the app's
    /// configuration, then <c>DOTNET_ENVIRONMENT</c>, then <c>ASPNETCORE_ENVIRONMENT</c> (a blank value counts as
    /// unset); <c>production</c> when none is set, as in Laravel's <c>config/app.php</c> and .NET.
    /// </summary>
    public static string EnvironmentName(AppConfig? config = null)
    {
        // A blank value counts as unset at every step.
        var name = Environment.GetEnvironmentVariable("APP_ENV");
        if (string.IsNullOrWhiteSpace(name))
            name = config?.Get("APP_ENV");
        if (string.IsNullOrWhiteSpace(name))
            name = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        if (string.IsNullOrWhiteSpace(name))
            name = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        return string.IsNullOrWhiteSpace(name) ? "production" : name.Trim();
    }

    /// <summary>True for an environment in <see cref="DevelopmentEnvironments"/> (case ignored).</summary>
    public static bool IsDevelopment(string environment)
        => DevelopmentEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> when the registered key is ephemeral outside a development
    /// environment; logs a warning (to <c>ILogger</c> when logging is registered, else standard error) inside one.
    /// </summary>
    public static void Validate(IServiceProvider services, string environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<AppKey>() is not { IsEphemeral: true })
            return;
        if (!IsDevelopment(environment))
            throw new InvalidOperationException(
                $"No application encryption key has been specified. Set APP_KEY (\"base64:\" and 32 random bytes, as AppKey.Generate() makes) " +
                $"before running in the {environment} environment; signed URLs and remember-me cookies are keyed with it.");
        const string warning = "WARNING: APP_KEY is not set. A random key is used for this process ({Environment} environment): signed URLs " +
                               "and remember-me cookies stop working when it restarts. Set APP_KEY before deploying.";
        if (services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.AppKey") is { } logger)
            logger.LogWarning(warning, environment);
        else
            Console.Error.WriteLine(warning.Replace("{Environment}", environment, StringComparison.Ordinal));
    }
}
