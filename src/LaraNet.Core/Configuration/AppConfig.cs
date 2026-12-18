using System.Text.Json;

namespace LaraNet.Core.Configuration;

/// <summary>
/// Minimal configuration store supporting appsettings.json and environment variable overrides. Since M22 it is one
/// layer of the application's <see cref="ConfigRepository"/>: its values are copied into the repository under dot
/// notation (<c>Section:Key</c> becomes <c>Section.Key</c>), below the configuration files, and <see cref="Get"/> falls
/// back to the repository for keys it does not hold itself.
/// </summary>
public sealed class AppConfig
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The application's configuration repository, attached when the application is built.</summary>
    public ConfigRepository? Repository { get; internal set; }

    /// <summary>The values loaded or set on this object (not the environment overrides).</summary>
    public IEnumerable<KeyValuePair<string, string>> Values => _values;

    public static AppConfig Load(string? jsonFilePath = null)
    {
        var config = new AppConfig();

        if (!string.IsNullOrEmpty(jsonFilePath) && File.Exists(jsonFilePath))
        {
            using var stream = File.OpenRead(jsonFilePath);
            using var doc = JsonDocument.Parse(stream);
            FlattenJson(doc.RootElement, string.Empty, config._values);
        }

        return config;
    }

    public string? Get(string key, string? defaultValue = null)
    {
        var envKey = key.Replace(':', '_').ToUpperInvariant();
        var envVal = Environment.GetEnvironmentVariable(envKey);
        if (!string.IsNullOrEmpty(envVal))
            return envVal;

        if (_values.TryGetValue(key, out var val))
            return val;
        return Repository?.Get(key.Replace(':', '.')) switch
        {
            null => defaultValue,
            string s => s,
            bool b => b ? "true" : "false",
            long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => defaultValue,
        };
    }

    public int GetInt(string key, int defaultValue)
    {
        var raw = Get(key);
        return int.TryParse(raw, out var parsed) ? parsed : defaultValue;
    }

    public AppConfig Set(string key, string value)
    {
        _values[key] = value;
        return this;
    }

    private static void FlattenJson(JsonElement element, string prefix, Dictionary<string, string> target)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                var nextKey = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}:{prop.Name}";
                FlattenJson(prop.Value, nextKey, target);
            }
        }
        else if (element.ValueKind != JsonValueKind.Null && element.ValueKind != JsonValueKind.Undefined)
        {
            target[prefix] = element.ToString();
        }
    }
}
