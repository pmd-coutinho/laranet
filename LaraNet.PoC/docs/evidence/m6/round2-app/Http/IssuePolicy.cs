using IssueTracker.Domain;
using LaraNet.Core.Auth;

namespace IssueTracker.Round2.Http;

public sealed class IssuePolicy : IResourcePolicy<User, Issue>
{
    public PolicyResult Authorize(User user, Issue issue, string ability)
        => IssueRules.CanUpdate(user, issue) ? PolicyResult.Allow() : PolicyResult.Deny(IssueMessages.NotOwner);
}
