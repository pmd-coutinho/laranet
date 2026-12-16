using LaraNet.Core.Auth;
using Publishing.Data;

namespace Publishing.App.App.Policies;

/// <summary>
/// Authorizes draft edits: only the post's owning author may edit, and only while the post is still a draft.
/// </summary>
public sealed class DraftEditPolicy : IResourcePolicy<AuthenticatedAuthor, EditablePost>
{
    public const string NotOwnerReason = "Only the post author can edit this draft.";
    public const string AlreadyPublishedReason = "Published posts cannot be edited.";

    public PolicyResult Authorize(AuthenticatedAuthor user, EditablePost resource, string ability)
    {
        if (!string.Equals(ability, PostAbilities.EditDraft, StringComparison.Ordinal))
            return PolicyResult.Deny("Action is not allowed.");

        if (resource.AuthorId != user.Id)
            return PolicyResult.Deny(NotOwnerReason, statusCode: 403);

        if (!string.Equals(resource.Status, PostStatus.Draft, StringComparison.Ordinal))
            return PolicyResult.Conflict(AlreadyPublishedReason);

        return PolicyResult.Allow();
    }
}
