using System.Linq.Expressions;
using LaraNet.Data;
using PoC.Data;

namespace PoC.App.App.Data;

public sealed class PublishedPostsScope : IQueryScope<PostEntity>
{
    public static readonly PublishedPostsScope Instance = new();

    private static readonly Expression<Func<PostEntity, bool>> IsPublished =
        static p => p.Status == PostStatus.Published;

    private PublishedPostsScope() { }

    public IQueryable<PostEntity> Apply(IQueryable<PostEntity> query)
        => query.Where(IsPublished);
}

public sealed class PostBySlugScope(string slug) : IQueryScope<PostEntity>
{
    public IQueryable<PostEntity> Apply(IQueryable<PostEntity> query)
        => query.Where(p => p.Slug == slug);
}

public static class PostScopes
{
    public static readonly IQueryScope<PostEntity> Published = PublishedPostsScope.Instance;

    public static IQueryScope<PostEntity> WithSlug(string slug) => new PostBySlugScope(slug);

    /// <summary>
    /// Single-predicate scope for hot single-row lookups, avoiding the ~1 KB EF Core expression-tree
    /// overhead of chaining two separate <c>Where</c> nodes.
    /// </summary>
    public static IQueryable<PostEntity> PublishedBySlug(this IQueryable<PostEntity> query, string slug)
        => query.Where(p => p.Status == PostStatus.Published && p.Slug == slug);

    public static readonly Expression<Func<PostEntity, Post>> ToPost =
        static p => new Post(p.Id, p.Slug, p.Title, p.Body, p.Status);

    public static readonly Expression<Func<PostEntity, PublishedPost>> ToPublishedPost =
        static p => new PublishedPost(
            p.Id,
            p.Slug,
            p.Title,
            p.Body,
            p.Status,
            p.Author.Name,
            p.PublishedAtUtc);

    public static readonly Expression<Func<PostEntity, PostSummary>> ToSummary =
        static p => new PostSummary(
            p.Id,
            p.Slug,
            p.Title,
            p.Status,
            p.Author.Name,
            p.CreatedAtUtc);
}
