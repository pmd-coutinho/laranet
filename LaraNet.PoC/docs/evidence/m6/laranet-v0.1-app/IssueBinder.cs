using IssueTracker.Domain;
using LaraNet.Core.Routing;

namespace IssueTracker.LaraNet;

public sealed class IssueBinder(IIssueStore store) : IRouteModelBinder<Issue, int>
{
    public ValueTask<Issue?> BindAsync(int id, CancellationToken ct = default)
        => ValueTask.FromResult(store.Find(id));
}
