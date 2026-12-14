using IssueTracker.Domain;
using LaraNet.Core.Http;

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
