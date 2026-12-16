using System.Text.Json.Serialization;
using LaraNet.Data;
using Publishing.App.App.Http.Requests;
using Publishing.Data;

namespace Publishing.App.App.Models;

public sealed record UserDto(int Id, string Name, string Email, string Role);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UserDto))]
[JsonSerializable(typeof(CreateUserRequest))]
[JsonSerializable(typeof(Post))]
[JsonSerializable(typeof(CreateDraftRequest))]
[JsonSerializable(typeof(UpdateDraftRequest))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(DbDiagnosticsSnapshot))]
[JsonSerializable(typeof(PublishedPost))]
[JsonSerializable(typeof(PostSummary))]
[JsonSerializable(typeof(PostPage))]
[JsonSerializable(typeof(PagedResult<PostSummary>), TypeInfoPropertyName = "PostSummaryPage")]
[JsonSerializable(typeof(PublishedEvent))]
[JsonSerializable(typeof(PublishedNotification))]
[JsonSerializable(typeof(PublishPostResponse))]
[JsonSerializable(typeof(NotificationRecord))]
[JsonSerializable(typeof(NotificationListResponse))]
[JsonSerializable(typeof(NotificationDiagnosticsSnapshot))]
public sealed partial class AppJsonContext : JsonSerializerContext;
