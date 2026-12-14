using System.Text.Json.Serialization;
using IssueTracker.Domain;

namespace IssueTracker.LaraNet;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(IssueList))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(ValidationErrors))]
[JsonSerializable(typeof(CreateIssueRequest))]
[JsonSerializable(typeof(UpdateIssueRequest))]
public sealed partial class AppJsonContext : JsonSerializerContext;
