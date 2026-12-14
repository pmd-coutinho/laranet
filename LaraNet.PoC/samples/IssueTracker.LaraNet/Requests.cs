using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.LaraNet;

// Fields that Validate() requires are declared non-nullable: that is their type in the actions, so they need no `!`.
// Validate() runs on the raw JSON values, where a missing field is still null, and its messages are the contract's.
// If it ever missed one, the dispatcher would answer 422 "The <field> field is required." instead of calling the action.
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

// GET /issues?status=&limit=. The dispatcher parses limit as an integer (limit=abc, limit= and limit=+5 get the
// contract's message instead of the default "The limit field must be a whole number."), then runs Validate() for the
// range and the status (status= arrives as "" and is rejected there). A repeated key (status=open&status=closed) gets
// each member's InvalidMessage, the SPEC's error, which is what Minimal API returns for the comma-joined value.
public sealed record IssueListQuery(
    [FromQuery(InvalidMessage = IssueRules.StatusInvalid)] string? Status,
    [FromQuery(InvalidMessage = IssueRules.LimitInvalid)] int? Limit) : IFormRequest
{
    public int ListLimit => Limit ?? IssueRules.DefaultListLimit;

    public Dictionary<string, string[]>? Validate() => IssueRules.ValidateListQuery(Status, Limit);
}
