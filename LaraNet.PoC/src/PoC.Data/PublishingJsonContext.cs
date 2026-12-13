using System.Text.Json.Serialization;

namespace PoC.Data;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Post))]
[JsonSerializable(typeof(CreatePostRequest))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(DbDiagnosticsSnapshot))]
public sealed partial class PublishingJsonContext : JsonSerializerContext;
