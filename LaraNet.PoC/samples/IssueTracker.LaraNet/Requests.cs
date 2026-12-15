using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;

namespace IssueTracker.LaraNet;

// M15: Laravel rules instead of hand-written checks. The messages are the contract's (SPEC.md), given per attribute
// as Laravel's messages() allows ("title" covers every rule of title). Fields the rules require are declared
// non-nullable: that is their type in the actions, so they need no `!`. A field missing from the JSON is null, which
// the rules see as a missing key.
public sealed record CreateIssueRequest(string Title, string? Description, string Priority) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|between:3,120",
        ["description"] = "nullable|string|max:2000",
        ["priority"] = ["required", Rule.In(IssuePriority.Low, IssuePriority.Normal, IssuePriority.High)],
    };

    public IReadOnlyDictionary<string, string> Messages() => IssueValidation.Messages;

    public void PrepareForValidation(ValidationArray data) => IssueValidation.TrimTitle(data);
}

public sealed record UpdateIssueRequest(string Title, string? Description, string Priority, string Status) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|between:3,120",
        ["description"] = "nullable|string|max:2000",
        ["priority"] = ["required", Rule.In(IssuePriority.Low, IssuePriority.Normal, IssuePriority.High)],
        ["status"] = ["required", Rule.In(IssueStatus.Open, IssueStatus.Closed)],
    };

    public IReadOnlyDictionary<string, string> Messages() => IssueValidation.Messages;

    public void PrepareForValidation(ValidationArray data) => IssueValidation.TrimTitle(data);
}

// GET /issues?status=&limit=. The dispatcher parses limit as an integer (limit=abc, limit= and limit=+5 get the
// contract's message instead of the default "The limit field must be a whole number."), then runs the rules for the
// range and the status (status= arrives as "" and fails filled). A repeated key (status=open&status=closed) gets
// each member's InvalidMessage, the SPEC's error, matching the Minimal API check of the raw value count.
public sealed record IssueListQuery(
    [FromQuery(InvalidMessage = IssueRules.StatusInvalid)] string? Status,
    [FromQuery(InvalidMessage = IssueRules.LimitInvalid)] int? Limit) : IFormRequest
{
    public int ListLimit => Limit ?? IssueRules.DefaultListLimit;

    public RuleSet Rules() => new()
    {
        ["status"] = "filled|in:open,closed",
        ["limit"] = "integer|between:1,100",
    };

    public IReadOnlyDictionary<string, string> Messages() => IssueValidation.Messages;
}

/// <summary>The contract's messages by attribute, and the trimming Laravel's TrimStrings middleware does.</summary>
internal static class IssueValidation
{
    public static readonly IReadOnlyDictionary<string, string> Messages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["title.required"] = IssueRules.TitleRequired,
        ["title"] = IssueRules.TitleLength,
        ["description"] = IssueRules.DescriptionLength,
        ["priority"] = IssueRules.PriorityInvalid,
        ["status"] = IssueRules.StatusInvalid,
        ["limit"] = IssueRules.LimitInvalid,
    };

    // The store saves the trimmed title, so its length is checked trimmed.
    public static void TrimTitle(ValidationArray data)
    {
        if (data["title"] is string title)
            data.Set("title", title.Trim());
    }
}
