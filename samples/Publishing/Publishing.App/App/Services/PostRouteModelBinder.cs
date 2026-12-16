using LaraNet.Core.Routing;
using Publishing.Data;

namespace Publishing.App.App.Services;

public sealed class PostRouteModelBinder(IPostStore store) : IRouteModelBinder<Post, string>
{
    public ValueTask<Post?> BindAsync(string slug, CancellationToken ct = default)
        => store.FindBySlugAsync(slug, ct);
}
