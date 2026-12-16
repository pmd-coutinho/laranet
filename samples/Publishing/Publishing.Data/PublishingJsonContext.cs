using System.Text.Json.Serialization;

namespace Publishing.Data;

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
[JsonSerializable(typeof(PublishedNotification))]
[JsonSerializable(typeof(PublishPostResponse))]
[JsonSerializable(typeof(NotificationRecord))]
[JsonSerializable(typeof(NotificationListResponse))]
[JsonSerializable(typeof(NotificationDiagnosticsSnapshot))]
public sealed partial class PublishingJsonContext : JsonSerializerContext;
