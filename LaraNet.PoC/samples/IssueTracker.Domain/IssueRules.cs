namespace IssueTracker.Domain;

/// <summary>Validation and ownership rules. Both samples must use these instead of re-implementing them.</summary>
public static class IssueRules
{
    public const int TitleMinLength = 3;
    public const int TitleMaxLength = 120;
    public const int DescriptionMaxLength = 2000;
    public const int DefaultListLimit = 20;
    public const int MaxListLimit = 100;

    public const string TitleRequired = "The title field is required.";
    public const string TitleLength = "The title must be between 3 and 120 characters.";
    public const string DescriptionLength = "The description may not be greater than 2000 characters.";
    public const string PriorityInvalid = "The priority must be one of: low, normal, high.";
    public const string StatusInvalid = "The status must be one of: open, closed.";
    public const string LimitInvalid = "The limit must be an integer between 1 and 100.";

    // GET /issues/search (SPEC.md). Each key has one message, so a parse failure and a range failure read the same.
    public const int SearchTextMaxLength = 100;
    public const int MaxSearchPage = 1000;
    public const string SearchTextRequired = "The q field is required.";
    public const string SearchTextInvalid = "The q must be 1 to 100 characters with no control characters.";
    public const string PriorityFilterInvalid = "The priority must be a comma-separated list of: low, normal, high.";
    public const string OwnerInvalid = "The owner must be a positive integer.";
    public const string SortInvalid = "The sort must be one of: newest, oldest, priority.";
    public const string PageInvalid = "The page must be an integer between 1 and 1000.";
    public const string PerPageInvalid = "The per_page must be an integer between 1 and 100.";

    /// <summary>Errors for a create request, or null when valid. <paramref name="priority"/> is required.</summary>
    public static Dictionary<string, string[]>? ValidateCreate(string? title, string? description, string? priority)
    {
        Dictionary<string, string[]>? errors = null;
        CheckCommon(ref errors, title, description, priority);
        return errors;
    }

    /// <summary>Errors for a full update (PUT) request, or null when valid. Every field except description is required.</summary>
    public static Dictionary<string, string[]>? ValidateUpdate(string? title, string? description, string? priority, string? status)
    {
        Dictionary<string, string[]>? errors = null;
        CheckCommon(ref errors, title, description, priority);
        if (!IssueStatus.IsValid(status))
            Add(ref errors, "status", StatusInvalid);
        return errors;
    }

    /// <summary>
    /// Validates the <c>GET /issues</c> query string. A missing value uses the default. Returns errors or null.
    /// </summary>
    public static Dictionary<string, string[]>? ValidateListQuery(string? status, string? limit, out int parsedLimit, bool repeatedStatus = false)
    {
        parsedLimit = DefaultListLimit;
        var invalidLimit = limit is not null && (limit.Contains('\0') ||
            !int.TryParse(limit, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out parsedLimit));
        // Report domain validation before binding errors, then binding errors in declaration order.
        var errors = ValidateListQuery(status, invalidLimit ? null : parsedLimit);
        if (repeatedStatus)
            Add(ref errors, "status", StatusInvalid);
        if (invalidLimit)
            Add(ref errors, "limit", LimitInvalid);
        if (invalidLimit || parsedLimit is < 1 or > MaxListLimit)
            parsedLimit = DefaultListLimit;
        return errors;
    }

    /// <summary>
    /// Validates an already-parsed <c>GET /issues</c> query, for frameworks that bind the query string to types.
    /// A null value is a missing one (the default applies). A limit that did not parse as an integer is the
    /// caller's to report with <see cref="LimitInvalid"/>. Returns errors or null.
    /// </summary>
    public static Dictionary<string, string[]>? ValidateListQuery(string? status, int? limit)
    {
        Dictionary<string, string[]>? errors = null;
        if (status is not null && !IssueStatus.IsValid(status))
            Add(ref errors, "status", StatusInvalid);
        if (limit is < 1 or > MaxListLimit)
            Add(ref errors, "limit", LimitInvalid);
        return errors;
    }

    /// <summary>
    /// Validates an already-parsed <c>GET /issues/search</c> query (SPEC.md). A null value is a missing key. An
    /// integer key that did not parse, and any repeated key, is the caller's to report with that key's message:
    /// pass null for it here. Returns errors or null.
    /// </summary>
    public static Dictionary<string, string[]>? ValidateSearch(
        string? q, string? status, string? priority, int? owner, string? sort, int? page, int? perPage)
    {
        Dictionary<string, string[]>? errors = null;
        if (q is null)
            Add(ref errors, "q", SearchTextRequired);
        else if (!IsSearchText(q))
            Add(ref errors, "q", SearchTextInvalid);
        if (status is not null && !IssueStatus.IsValid(status))
            Add(ref errors, "status", StatusInvalid);
        if (priority is not null && ParsePriorities(priority) is null)
            Add(ref errors, "priority", PriorityFilterInvalid);
        if (owner is < 1)
            Add(ref errors, "owner", OwnerInvalid);
        if (sort is not null && !IssueSort.IsValid(sort))
            Add(ref errors, "sort", SortInvalid);
        if (page is < 1 or > MaxSearchPage)
            Add(ref errors, "page", PageInvalid);
        if (perPage is < 1 or > MaxListLimit)
            Add(ref errors, "per_page", PerPageInvalid);
        return errors;
    }

    /// <summary>The search a valid query describes. Call only when <see cref="ValidateSearch"/> returned null.</summary>
    public static IssueSearch ToSearch(
        string q, string? status, string? priority, int? owner, string? sort, int? page, int? perPage)
        => new(q.Trim(), status, priority is null ? null : ParsePriorities(priority), owner,
            sort ?? IssueSort.Newest, page ?? 1, perPage ?? DefaultListLimit);

    /// <summary>Splits <c>low,high</c> into its priorities. Null when any entry is empty or unknown.</summary>
    public static IReadOnlyList<string>? ParsePriorities(string value)
    {
        var parts = value.Split(',');
        foreach (var part in parts)
        {
            if (!IssuePriority.IsValid(part))
                return null;
        }
        return parts;
    }

    private static bool IsSearchText(string value)
    {
        var trimmed = value.AsSpan().Trim();
        if (trimmed.Length is < 1 or > SearchTextMaxLength)
            return false;
        foreach (var c in value)
        {
            if (c is <= '\u001F' or '\u007F')
                return false;
        }
        return true;
    }

    public static bool CanUpdate(User user, Issue issue) => issue.OwnerId == user.Id;

    /// <summary>Trims the title the way the store saves it. Call after validation.</summary>
    public static string NormalizeTitle(string title) => title.Trim();

    private static void CheckCommon(ref Dictionary<string, string[]>? errors, string? title, string? description, string? priority)
    {
        var trimmed = title?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            Add(ref errors, "title", TitleRequired);
        else if (trimmed.Length is < TitleMinLength or > TitleMaxLength)
            Add(ref errors, "title", TitleLength);

        if (description is { Length: > DescriptionMaxLength })
            Add(ref errors, "description", DescriptionLength);

        if (!IssuePriority.IsValid(priority))
            Add(ref errors, "priority", PriorityInvalid);
    }

    private static void Add(ref Dictionary<string, string[]>? errors, string field, string message)
        => (errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal))[field] = [message];
}
