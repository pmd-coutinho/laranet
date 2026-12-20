using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LaraNet.Telescope.Serialization;

/// <summary>
/// Source-generated JSON serialization context for Native AOT compatibility.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(TelescopeEntryDto))]
[JsonSerializable(typeof(TelescopeListResponse))]
[JsonSerializable(typeof(TelescopeDetailResponse))]
[JsonSerializable(typeof(TelescopeMonitoredTagsResponse))]
[JsonSerializable(typeof(TelescopeRecordingStatusResponse))]
[JsonSerializable(typeof(TelescopeStatusMessage))]
[JsonSerializable(typeof(TelescopeDashboardProps))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
public partial class TelescopeJsonContext : JsonSerializerContext;

public sealed class TelescopeEntryDto
{
    public long Sequence { get; set; }
    public string Id { get; set; } = string.Empty;
    public string BatchId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string? FamilyHash { get; set; }
    public JsonObject Content { get; set; } = new();
    public List<string> Tags { get; set; } = [];
    public string CreatedAt { get; set; } = string.Empty;
    public int? Occurrences { get; set; }
}

public sealed class TelescopeListResponse
{
    public List<TelescopeEntryDto> Entries { get; set; } = [];
    public string Status { get; set; } = "enabled";
}

public sealed class TelescopeDetailResponse
{
    public TelescopeEntryDto Entry { get; set; } = new();
    public List<TelescopeEntryDto> Batch { get; set; } = [];
}

public sealed class TelescopeMonitoredTagsResponse
{
    public List<string> Tags { get; set; } = [];
}

public sealed class TelescopeRecordingStatusResponse
{
    public bool Recording { get; set; }
    public string Status { get; set; } = "enabled";
}

public sealed class TelescopeStatusMessage
{
    public string Status { get; set; } = "ok";
}

public sealed class TelescopeDashboardProps
{
    public string Path { get; set; } = "telescope";
    public string Screen { get; set; } = "requests";
    public string? EntryId { get; set; }
    public bool Recording { get; set; } = true;
    public bool NightMode { get; set; }
    public string Environment { get; set; } = "local";
    public string CsrfToken { get; set; } = string.Empty;
}
