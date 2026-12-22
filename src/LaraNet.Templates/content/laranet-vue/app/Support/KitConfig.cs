using LaraNet.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNetVue.App.Support;

/// <summary>
/// Reads the values of <c>config/*.json</c> (<c>ConfigRepository</c>) for the starter kit. The files use the
/// <c>{"$env": "NAME", "default": ...}</c> syntax where Laravel's config files call <c>env()</c>, so the environment still
/// decides, and a value edited in the file takes effect on the next start (or <c>config:cache</c>).
/// </summary>
public static class KitConfig
{
    /// <summary>The repository the framework registered, while providers are still registering their services.</summary>
    public static ConfigRepository? Of(IServiceCollection services)
        => services.LastOrDefault(static d => d.ServiceType == typeof(ConfigRepository))?.ImplementationInstance as ConfigRepository;

    /// <summary>A string value, or <paramref name="fallback"/> when the key is missing or null.</summary>
    public static string Text(ConfigRepository? config, string key, string fallback)
        => config?.Get(key) switch
        {
            null => fallback,
            string text => text,
            var other => Convert.ToString(other, System.Globalization.CultureInfo.InvariantCulture) ?? fallback,
        };

    /// <summary>A string value that may be absent: null for a missing key, a null value or an empty string.</summary>
    public static string? OptionalText(ConfigRepository? config, string key)
        => config?.Get(key) switch
        {
            null => null,
            string { Length: 0 } => null,
            string text => text,
            var other => Convert.ToString(other, System.Globalization.CultureInfo.InvariantCulture),
        };

    /// <summary>An integer value (a number, or a numeric string such as an environment variable), or <paramref name="fallback"/>.</summary>
    public static int Int(ConfigRepository? config, string key, int fallback)
        => config?.Get(key) switch
        {
            int i => i,
            long l => (int)l,
            double d => (int)d,
            string s when int.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback,
        };

    /// <summary>A flag cast like PHP casts it (<c>(bool)</c>), or <paramref name="fallback"/> when the key is missing or null.</summary>
    public static bool Flag(ConfigRepository? config, string key, bool fallback)
        => config?.Get(key) is { } value ? Env.IsTruthy(value) : fallback;

    /// <summary>The same flag, for a request: <c>Features.Registration</c> and the like read <c>config/fortify.json</c>.</summary>
    public static bool Flag(IServiceProvider services, string key, bool fallback)
        => Flag(services.GetService<ConfigRepository>(), key, fallback);
}
