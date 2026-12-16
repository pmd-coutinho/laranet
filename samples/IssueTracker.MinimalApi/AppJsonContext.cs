using System.Text.Json;
using System.Text.Json.Serialization;
using IssueTracker.Domain;

namespace IssueTracker.MinimalApi;

public sealed record CreateIssueRequest(string? Title, string? Description, string? Priority);

public sealed record UpdateIssueRequest(string? Title, string? Description, string? Priority, string? Status);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CreateIssueRequest))]
[JsonSerializable(typeof(UpdateIssueRequest))]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(IssueList))]
[JsonSerializable(typeof(IssueSearchPage))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(ValidationErrors))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
