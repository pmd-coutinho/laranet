using System.Text.Json.Serialization;
using IssueTracker.Domain;
using IssueTracker.Round2.Requests;

namespace IssueTracker.Round2;

public sealed record ApiInfo(string Name, string Framework);

/// <summary>
/// Source-generated JSON metadata. Add a [JsonSerializable] line for every request and response type.
/// The LaraNet generator only finds contexts declared in this project.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ApiInfo))]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(IssueList))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(CreateIssueRequest))]
[JsonSerializable(typeof(UpdateIssueRequest))]
public sealed partial class AppJsonContext : JsonSerializerContext;
