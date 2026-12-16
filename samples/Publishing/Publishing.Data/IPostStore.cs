namespace Publishing.Data;

public interface IPostStore
{
    ValueTask<Post?> FindBySlugAsync(string slug, CancellationToken ct = default);
    Task<CreatePostResult> CreateDraftAsync(CreatePostRequest request, CancellationToken ct = default);
}
