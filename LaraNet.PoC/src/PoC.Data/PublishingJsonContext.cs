using System.Text.Json.Serialization;

namespace PoC.Data;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Post))]
[JsonSerializable(typeof(CreatePostRequest))]
[JsonSerializable(typeof(UpdatePostRequest))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(DbDiagnosticsSnapshot))]
[JsonSerializable(typeof(PublishedPost))]
[JsonSerializable(typeof(PostSummary))]
[JsonSerializable(typeof(PostPage))]
[JsonSerializable(typeof(PublishedEvent))]
[JsonSerializable(typeof(PublishPostResponse))]
public sealed partial class PublishingJsonContext : JsonSerializerContext;
