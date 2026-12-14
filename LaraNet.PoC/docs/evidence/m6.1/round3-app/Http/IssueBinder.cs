using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

namespace IssueTracker.Round3.Http;

public sealed class IssueBinder(IIssueStore store) : IRouteModelBinder<Issue, int>
{
    private static readonly Response Missing = Response.Error(IssueMessages.NotFound, 404).Freeze();

    public ValueTask<Issue?> BindAsync(int id, CancellationToken ct = default) => ValueTask.FromResult(store.Find(id));

    public Response NotFoundResponse => Missing;
}

public sealed class IssuePolicy : LaraNet.Core.Auth.IResourcePolicy<User, Issue>
{
    public LaraNet.Core.Auth.PolicyResult Authorize(User user, Issue issue, string ability)
        => IssueRules.CanUpdate(user, issue)
            ? LaraNet.Core.Auth.PolicyResult.Allow()
            : LaraNet.Core.Auth.PolicyResult.Deny(IssueMessages.NotOwner);
}
