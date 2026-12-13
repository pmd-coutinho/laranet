using LaraNet.Core.Routing;
using PoC.Data;

namespace PoC.App.App.Services;

public sealed class DatabasePostRouteModelBinder(IPostStore store) : IRouteModelBinder<Post, string>
{
    public ValueTask<Post?> BindAsync(string slug, CancellationToken ct = default)
        => store.FindBySlugAsync(slug, ct);
}
