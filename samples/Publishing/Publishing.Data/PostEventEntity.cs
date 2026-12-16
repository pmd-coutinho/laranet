namespace Publishing.Data;

public sealed class PostEventEntity
{
    public int Id { get; set; }
    public int PostId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; set; }
    public PostEntity Post { get; set; } = null!;
}
