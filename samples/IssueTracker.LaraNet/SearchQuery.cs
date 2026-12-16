using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;

namespace IssueTracker.LaraNet;

// GET /issues/search (SPEC.md): the second strict [FromQuery] consumer. The dispatcher rejects repeated keys and
// integers that do not parse, with each key's message. The rules check the rest (M15). Two members stay strings that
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
    public RuleSet Rules() => new()
    {
        // 1 to 100 characters once trimmed, none of them a control character. q= is present but not filled.
        ["q"] = ["bail", "present", "filled", "not_regex:/[\\x00-\\x1F\\x7F]/", "regex:/^\\s*\\S(?:.{0,98}\\S)?\\s*$/su"],
        ["status"] = "filled|in:open,closed",
        ["priority"] = ["bail", "filled", "regex:/^(?:low|normal|high)(?:,(?:low|normal|high))*$/D"],
        ["owner"] = "integer|min:1",
        ["sort"] = "filled|in:newest,oldest,priority",
        ["page"] = "integer|between:1,1000",
        ["per_page"] = "integer|between:1,100",
    };

    public IReadOnlyDictionary<string, string> Messages() => SearchMessages;

    private static readonly IReadOnlyDictionary<string, string> SearchMessages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["q.present"] = IssueRules.SearchTextRequired,
        ["q"] = IssueRules.SearchTextInvalid,
        ["status"] = IssueRules.StatusInvalid,
        ["priority"] = IssueRules.PriorityFilterInvalid,
        ["owner"] = IssueRules.OwnerInvalid,
        ["sort"] = IssueRules.SortInvalid,
        ["page"] = IssueRules.PageInvalid,
        ["per_page"] = IssueRules.PerPageInvalid,
    };

    public IssueSearch ToSearch() => IssueRules.ToSearch(Q, Status, Priority, Owner, Sort, Page, PerPage);
}
