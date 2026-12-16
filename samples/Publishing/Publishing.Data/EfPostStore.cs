using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Publishing.Data;

public sealed class EfPostStore(PublishingDbContext db) : IPostStore
{
    public ValueTask<Post?> FindBySlugAsync(string slug, CancellationToken ct = default)
    {
        return new ValueTask<Post?>(db.Posts
            .AsNoTracking()
            .Where(p => p.Slug == slug)
            .Select(p => new Post(p.Id, p.Slug, p.Title, p.Body, p.Status))
            .FirstOrDefaultAsync(ct));
    }

    public async Task<CreatePostResult> CreateDraftAsync(CreatePostRequest request, CancellationToken ct = default)
    {
        var entity = new PostEntity
        {
            Slug = request.Slug,
            Title = request.Title,
            Body = request.Body,
            Status = PostStatus.Draft,
            AuthorId = PostDatabaseInitializer.DefaultAuthorId,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        db.Posts.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(entity).State = EntityState.Detached;
            return CreatePostResult.Conflict(request.Slug);
        }

        return CreatePostResult.Created(new Post(entity.Id, entity.Slug, entity.Title, entity.Body, entity.Status));
    }
}
