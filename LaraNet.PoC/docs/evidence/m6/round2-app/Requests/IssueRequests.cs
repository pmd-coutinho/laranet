using IssueTracker.Domain;
using LaraNet.Core.Http;

namespace IssueTracker.Round2.Requests;

public sealed record CreateIssueRequest(string? Title, string? Description, string? Priority) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => IssueRules.ValidateCreate(Title, Description, Priority);
}

public sealed record UpdateIssueRequest(string? Title, string? Description, string? Priority, string? Status) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => IssueRules.ValidateUpdate(Title, Description, Priority, Status);
}
