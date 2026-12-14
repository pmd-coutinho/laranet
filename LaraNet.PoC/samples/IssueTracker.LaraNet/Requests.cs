using IssueTracker.Domain;
using LaraNet.Core.Http;

namespace IssueTracker.LaraNet;

// Fields that Validate() requires are declared non-nullable: that is their type once validation passes, so the
// actions need no `!`. System.Text.Json still stores null for a missing or null JSON value (it does not enforce
// nullable annotations unless RespectNullableAnnotations is on), so Validate() must treat them as possibly null.
public sealed record CreateIssueRequest(string Title, string? Description, string Priority) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => IssueRules.ValidateCreate(Title, Description, Priority);
}

public sealed record UpdateIssueRequest(string Title, string? Description, string Priority, string Status) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => IssueRules.ValidateUpdate(Title, Description, Priority, Status);
}
