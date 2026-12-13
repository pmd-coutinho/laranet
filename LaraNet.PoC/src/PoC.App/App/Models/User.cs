using System.Text.Json.Serialization;
using PoC.App.App.Http.Requests;
using PoC.Data;

namespace PoC.App.App.Models;

public sealed record UserDto(int Id, string Name, string Email, string Role);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UserDto))]
[JsonSerializable(typeof(CreateUserRequest))]
[JsonSerializable(typeof(Post))]
[JsonSerializable(typeof(CreateDraftRequest))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(DbDiagnosticsSnapshot))]
public sealed partial class AppJsonContext : JsonSerializerContext;
