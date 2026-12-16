using System.Linq.Expressions;
using LaraNet.Core.Routing;
using Microsoft.EntityFrameworkCore;
using Publishing.Data;

namespace Publishing.App.App.Services;

/// <summary>
/// Loads the fields a draft edit needs, by slug, in one untracked query. Registered by convention:
/// GeneratedRouteRegistry.RegisterControllers finds it. A miss returns the default plain-text 404.
/// </summary>
public sealed class EditablePostRouteModelBinder(PublishingDbContext db) : IRouteModelBinder<EditablePost, string>
{
    private static readonly Expression<Func<PostEntity, EditablePost>> ToEditablePost =
        static p => new EditablePost(p.Id, p.Slug, p.Title, p.Body, p.Status, p.AuthorId);

    public ValueTask<EditablePost?> BindAsync(string slug, CancellationToken ct = default)
        => new(db.Posts
            .AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(ToEditablePost)
            .FirstOrDefaultAsync(ct));
}
