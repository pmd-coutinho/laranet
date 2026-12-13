namespace PoC.Data;

public sealed class PostEntity
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Status { get; set; } = PostStatus.Draft;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
