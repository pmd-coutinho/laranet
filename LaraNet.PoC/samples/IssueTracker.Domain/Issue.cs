namespace IssueTracker.Domain;

/// <summary>An issue as stored and as returned by the HTTP API (serialize with camelCase names).</summary>
public sealed record Issue(
    int Id,
    int OwnerId,
    string Title,
    string Description,
    string Priority,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Response body for <c>GET /issues</c>.</summary>
public sealed record IssueList(IReadOnlyList<Issue> Items);

/// <summary>Response body for <c>GET /issues/search</c>. <see cref="Total"/> counts every match before paging.</summary>
public sealed record IssueSearchPage(IReadOnlyList<Issue> Items, int Page, int PerPage, int Total);

/// <summary>
/// A validated <c>GET /issues/search</c> query. Build it with <see cref="IssueRules.ToSearch"/> after
/// <see cref="IssueRules.ValidateSearch"/> returned no errors. A null filter matches every issue.
/// </summary>
public sealed record IssueSearch(
    string Text,
    string? Status,
    IReadOnlyList<string>? Priorities,
    int? OwnerId,
    string Sort,
    int Page,
    int PerPage);

public static class IssueSort
{
    public const string Newest = "newest";
    public const string Oldest = "oldest";
    public const string Priority = "priority";

    public static bool IsValid(string? value) => value is Newest or Oldest or Priority;
}

/// <summary>Body for 401, 403 and 404 responses (and the framework's 400/415 bodies).</summary>
public sealed record ErrorResponse(string Error);

/// <summary>Body for 422 responses: field name to messages.</summary>
public sealed record ValidationErrors(Dictionary<string, string[]> Errors);

public static class IssuePriority
{
    public const string Low = "low";
    public const string Normal = "normal";
    public const string High = "high";

    public static bool IsValid(string? value) => value is Low or Normal or High;
}

public static class IssueStatus
{
    public const string Open = "open";
    public const string Closed = "closed";

    public static bool IsValid(string? value) => value is Open or Closed;
}

/// <summary>Fixed response messages from the HTTP contract (samples/SPEC.md).</summary>
public static class IssueMessages
{
    public const string AuthenticationRequired = "Authentication required.";
    public const string NotFound = "Issue not found.";
    public const string NotOwner = "Only the issue owner can update it.";
}
