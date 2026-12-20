using LaraNet.Core.Http;
using LaraNet.Core.Inertia;

namespace LaraNet.Telescope.Http;

/// <summary>
/// Isolated Inertia v3 middleware for Telescope routes. Overrides <see cref="RootView"/> and <see cref="Version"/>
/// so Telescope's embedded dashboard never interferes with the host application's Inertia setup.
/// </summary>
public sealed class TelescopeInertiaMiddleware(
    EmbeddedAssetHandler assets,
    TelescopeOptions options) : HandleInertiaRequests
{
    public override string? Version(Request request) => assets.AssetVersion;

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
        => (req, model) => assets.RenderRootView(req, model, options);
}
