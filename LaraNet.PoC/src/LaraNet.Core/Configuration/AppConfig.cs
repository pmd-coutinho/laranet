using System.Text.Json;

namespace LaraNet.Core.Configuration;

/// <summary>
/// Minimal configuration store supporting appsettings.json and environment variable overrides.
/// </summary>
public sealed class AppConfig
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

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

        return _values.TryGetValue(key, out var val) ? val : defaultValue;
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
