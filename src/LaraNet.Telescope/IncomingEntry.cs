using System.Text.Json.Nodes;

namespace LaraNet.Telescope;

/// <summary>
/// A Telescope entry waiting to be stored (Laravel's <c>IncomingEntry</c>).
/// Content is stored as a <see cref="JsonObject"/> for zero-reflection Native AOT serialization.
/// </summary>
public sealed class IncomingEntry
{
    private JsonObject? _content;
    internal string? PreSerializedContentJson { get; private set; }

    public Guid Uuid { get; set; } = Guid.NewGuid();
    public Guid BatchId { get; set; }
    public string Type { get; set; } = string.Empty;
    public string? FamilyHash { get; set; }
    public bool ShouldDisplayOnIndex { get; set; } = true;

    public JsonObject Content
    {
        get => _content ??= (PreSerializedContentJson is not null
            ? JsonNode.Parse(PreSerializedContentJson) as JsonObject ?? new JsonObject()
            : new JsonObject());
        set
        {
            _content = value ?? new JsonObject();
            PreSerializedContentJson = null;
        }
    }

    public List<string> Tags { get; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    internal string GetContentJson() => PreSerializedContentJson ?? (_content ??= new JsonObject()).ToJsonString();

    internal static IncomingEntry FromPreSerialized(
        Guid uuid,
        Guid batchId,
        string type,
        string contentJson,
        DateTimeOffset createdAt,
        string? familyHash = null,
        bool shouldDisplayOnIndex = true) => new()
    {
        Uuid = uuid,
        BatchId = batchId,
        Type = type,
        FamilyHash = familyHash,
        ShouldDisplayOnIndex = shouldDisplayOnIndex,
        PreSerializedContentJson = contentJson,
        CreatedAt = createdAt,
    };

    public static IncomingEntry Make(string type, JsonObject content)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(content);
        return new IncomingEntry { Type = type, Content = content };
    }

    public IncomingEntry WithTags(IEnumerable<string> tags)
    {
        foreach (var tag in tags)
        {
            if (!string.IsNullOrWhiteSpace(tag) && !Tags.Contains(tag, StringComparer.Ordinal))
                Tags.Add(tag);
        }
        return this;
    }

    public IncomingEntry WithTag(string tag)
    {
        if (!string.IsNullOrWhiteSpace(tag) && !Tags.Contains(tag, StringComparer.Ordinal))
            Tags.Add(tag);
        return this;
    }

    public IncomingEntry WithFamilyHash(string? hash)
    {
        FamilyHash = hash;
        return this;
    }

    public bool IsReportableException() => Type == EntryType.Exception;
    public bool IsFailedRequest() => Type == EntryType.Request && (Content["response_status"]?.GetValue<int>() ?? 200) >= 500;
    public bool IsFailedJob() => Type == EntryType.Job && string.Equals(Content["status"]?.GetValue<string>(), "failed", StringComparison.OrdinalIgnoreCase);
    public bool IsScheduledTask() => Type == EntryType.Schedule;
    public bool IsSlowQuery() => Type == EntryType.Query && (Content["slow"]?.GetValue<bool>() ?? false);
    public bool IsMonitoredTag(IReadOnlySet<string> monitoredTags)
    {
        if (monitoredTags.Count == 0 || Tags.Count == 0)
            return false;
        foreach (var tag in Tags)
        {
            if (monitoredTags.Contains(tag))
                return true;
        }
        return false;
    }
}

/// <summary>
/// A deferred update to an existing entry (for example updating a pending job entry to processed/failed).
/// </summary>
public sealed class EntryUpdate
{
    public Guid Uuid { get; init; }
    public string Type { get; init; } = string.Empty;
    public JsonObject Changes { get; init; } = new();
    public List<string> TagsToAdd { get; } = [];
    public List<string> TagsToRemove { get; } = [];
}

/// <summary>A stored Telescope entry returned by <see cref="Storage.IEntriesRepository"/>.</summary>
public sealed class EntryResult
{
    public long Sequence { get; set; }
    public Guid Uuid { get; set; }
    public Guid BatchId { get; set; }
    public string Type { get; set; } = string.Empty;
    public string? FamilyHash { get; set; }
    public bool ShouldDisplayOnIndex { get; set; } = true;
    public JsonObject Content { get; set; } = new();
    public List<string> Tags { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public int? Occurrences { get; set; }
}

/// <summary>Query filters for listing Telescope entries.</summary>
public sealed class EntryQueryOptions
{
    public long? BeforeSequence { get; set; }
    public int Limit { get; set; } = 50;
    public string? Tag { get; set; }
    public string? FamilyHash { get; set; }
    public Guid? BatchId { get; set; }
}
