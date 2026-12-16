using System.Collections.Concurrent;

namespace Publishing.Data;

public sealed class InMemoryPostStore : IPostStore
{
    private readonly ConcurrentDictionary<string, Post> _posts = new(StringComparer.Ordinal);
    private int _nextId;

    public InMemoryPostStore()
    {
        var id = 0;
        foreach (var seed in PostDatabaseInitializer.CanonicalSeedPosts)
        {
            id++;
            _posts[seed.Slug] = new Post(id, seed.Slug, seed.Title, seed.Body, seed.Status);
        }
        _nextId = id;
    }

    public ValueTask<Post?> FindBySlugAsync(string slug, CancellationToken ct = default)
        => ValueTask.FromResult(_posts.TryGetValue(slug, out var post) ? post : null);

    public Task<CreatePostResult> CreateDraftAsync(CreatePostRequest request, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var post = new Post(id, request.Slug, request.Title, request.Body, PostStatus.Draft);
        if (!_posts.TryAdd(request.Slug, post))
            return Task.FromResult(CreatePostResult.Conflict(request.Slug));

        return Task.FromResult(CreatePostResult.Created(post));
    }
}
