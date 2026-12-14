using System.Collections.Concurrent;

namespace IssueTracker.Domain;

public interface IIssueStore
{
    /// <summary>Newest first (highest id first), optionally filtered by status.</summary>
    IReadOnlyList<Issue> List(string? status, int limit);

    /// <summary>One page of the issues that match <paramref name="search"/>, in its sort order.</summary>
    IssueSearchPage Search(IssueSearch search);

    Issue? Find(int id);

    Issue Create(int ownerId, string title, string? description, string priority);

    /// <summary>Replaces the editable fields. Returns null when the issue does not exist.</summary>
    Issue? Update(int id, string title, string? description, string priority, string status);
}

/// <summary>
/// Thread-safe in-memory store. Register it as a singleton. Ids are assigned sequentially from 1.
/// </summary>
public sealed class InMemoryIssueStore : IIssueStore
{
    /// <summary>Number of issues created by <see cref="CreateSeeded"/>.</summary>
    public const int SeedCount = 200;

    private static readonly DateTimeOffset SeedTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly ConcurrentDictionary<int, Issue> _issues = new();
    private readonly TimeProvider _time;
    private int _lastId;

    public InMemoryIssueStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>
    /// A store with <see cref="SeedCount"/> issues. Odd ids belong to Alice and even ids to Bob.
    /// Every third issue is closed and priorities rotate low, normal, high.
    /// </summary>
    public static InMemoryIssueStore CreateSeeded(TimeProvider? time = null)
    {
        var store = new InMemoryIssueStore(time);
        for (var i = 1; i <= SeedCount; i++)
        {
            var owner = i % 2 == 1 ? DemoUsers.Alice.Id : DemoUsers.Bob.Id;
            var priority = (i % 3) switch { 0 => IssuePriority.Low, 1 => IssuePriority.Normal, _ => IssuePriority.High };
            var status = i % 3 == 0 ? IssueStatus.Closed : IssueStatus.Open;
            var at = SeedTime.AddMinutes(i);
            store._issues[i] = new Issue(i, owner, $"Seed issue {i}", $"Seeded description {i}.", priority, status, at, at);
        }
        store._lastId = SeedCount;
        return store;
    }

    public IReadOnlyList<Issue> List(string? status, int limit)
    {
        var result = new List<Issue>(Math.Min(limit, 128));
        for (var id = Volatile.Read(ref _lastId); id >= 1 && result.Count < limit; id--)
        {
            if (_issues.TryGetValue(id, out var issue) && (status is null || issue.Status == status))
                result.Add(issue);
        }
        return result;
    }

    public IssueSearchPage Search(IssueSearch search)
    {
        var matches = new List<Issue>();
        for (var id = Volatile.Read(ref _lastId); id >= 1; id--)
        {
            if (_issues.TryGetValue(id, out var issue) && Matches(issue, search))
                matches.Add(issue);
        }
        // Matches are collected newest first.
        if (search.Sort == IssueSort.Oldest)
            matches.Reverse();
        else if (search.Sort == IssueSort.Priority)
            matches = [.. matches.OrderBy(static i => PriorityRank(i.Priority))];   // stable: newest first within a rank

        var skip = (long)(search.Page - 1) * search.PerPage;
        var items = skip >= matches.Count
            ? []
            : matches.GetRange((int)skip, (int)Math.Min(search.PerPage, matches.Count - skip));
        return new IssueSearchPage(items, search.Page, search.PerPage, matches.Count);
    }

    private static bool Matches(Issue issue, IssueSearch search)
        => issue.Title.Contains(search.Text, StringComparison.OrdinalIgnoreCase)
           && (search.Status is null || issue.Status == search.Status)
           && (search.Priorities is null || search.Priorities.Contains(issue.Priority))
           && (search.OwnerId is null || issue.OwnerId == search.OwnerId);

    private static int PriorityRank(string priority) => priority switch
    {
        IssuePriority.High => 0,
        IssuePriority.Normal => 1,
        _ => 2,
    };

    public Issue? Find(int id) => _issues.TryGetValue(id, out var issue) ? issue : null;

    public Issue Create(int ownerId, string title, string? description, string priority)
    {
        var id = Interlocked.Increment(ref _lastId);
        var now = _time.GetUtcNow();
        var issue = new Issue(id, ownerId, IssueRules.NormalizeTitle(title), description ?? string.Empty,
            priority, IssueStatus.Open, now, now);
        _issues[id] = issue;
        return issue;
    }

    public Issue? Update(int id, string title, string? description, string priority, string status)
    {
        while (_issues.TryGetValue(id, out var current))
        {
            var updated = current with
            {
                Title = IssueRules.NormalizeTitle(title),
                Description = description ?? string.Empty,
                Priority = priority,
                Status = status,
                UpdatedAt = _time.GetUtcNow()
            };
            if (_issues.TryUpdate(id, updated, current))
                return updated;
        }
        return null;
    }
}
