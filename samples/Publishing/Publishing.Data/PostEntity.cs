namespace Publishing.Data;

public sealed class PostEntity
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Status { get; set; } = PostStatus.Draft;
    public int AuthorId { get; set; } = PostDatabaseInitializer.DefaultAuthorId;
    public AuthorEntity Author { get; set; } = null!;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
}
