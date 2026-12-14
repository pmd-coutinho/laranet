using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.LaraNet;

// GET /issues/search (SPEC.md): the second strict [FromQuery] consumer. The dispatcher rejects repeated keys and
// integers that do not parse, with each key's message. Validate() checks the rest. Two members stay strings that
// the domain parses, because the binder cannot express them: the comma-separated priority list (a list member
// would need repeated keys), and sort, whose values are case-sensitive (an enum member matches names in any case).
public sealed record IssueSearchQuery(
    [FromQuery(InvalidMessage = IssueRules.SearchTextInvalid)] string Q,
    [FromQuery(InvalidMessage = IssueRules.StatusInvalid)] string? Status,
    [FromQuery(InvalidMessage = IssueRules.PriorityFilterInvalid)] string? Priority,
    [FromQuery(InvalidMessage = IssueRules.OwnerInvalid)] int? Owner,
    [FromQuery(InvalidMessage = IssueRules.SortInvalid)] string? Sort,
    [FromQuery(InvalidMessage = IssueRules.PageInvalid)] int? Page,
    [FromQuery(Name = "per_page", InvalidMessage = IssueRules.PerPageInvalid)] int? PerPage) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => IssueRules.ValidateSearch(Q, Status, Priority, Owner, Sort, Page, PerPage);

    public IssueSearch ToSearch() => IssueRules.ToSearch(Q, Status, Priority, Owner, Sort, Page, PerPage);
}
