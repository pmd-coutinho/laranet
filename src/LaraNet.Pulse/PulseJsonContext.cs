using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LaraNet.Pulse;

/// <summary>Wire DTO used by Redis Streams ingest (100% Native AOT compatible).</summary>
public sealed record PulseWireItem(
    string Kind,
    long Timestamp,
    string Type,
    string Key,
    long? NumericValue,
    string? StringValue,
    string[]? Aggregates,
    bool OnlyBuckets);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PulseWireItem))]
[JsonSerializable(typeof(List<PulseWireItem>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class PulseJsonContext : JsonSerializerContext;
