using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.Round4.Requests;

public sealed record CreateIssueRequest(string Title, string? Description, string Priority) : IFormRequest
{
    public Dictionary<string, string[]>? Validate() => IssueRules.ValidateCreate(Title, Description, Priority);
}

public sealed record UpdateIssueRequest(string Title, string? Description, string Priority, string Status) : IFormRequest
{
    public Dictionary<string, string[]>? Validate() => IssueRules.ValidateUpdate(Title, Description, Priority, Status);
}

public sealed record IssueListQuery(
    [FromQuery(InvalidMessage = IssueRules.StatusInvalid)] string? Status,
    [FromQuery(InvalidMessage = IssueRules.LimitInvalid)] int? Limit) : IFormRequest
{
    public int ListLimit => Limit ?? IssueRules.DefaultListLimit;

    public Dictionary<string, string[]>? Validate() => IssueRules.ValidateListQuery(Status, Limit);
}
