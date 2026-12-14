using System.Text.Json.Serialization;
using IssueTracker.Domain;

namespace IssueTracker.LaraNet;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(IssueList))]
[JsonSerializable(typeof(IssueSearchPage))]
[JsonSerializable(typeof(CreateIssueRequest))]
[JsonSerializable(typeof(UpdateIssueRequest))]
public sealed partial class AppJsonContext : JsonSerializerContext;
