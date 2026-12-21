using System.Net;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;

namespace LaraNet.Pulse.Http;

/// <summary>
/// Isolated Inertia v3 middleware for the embedded Pulse Vue 3 dashboard.
/// Serves self-contained embedded assets (no CDN) and never collides with a host application's Inertia root view.
/// </summary>
public sealed class PulseInertiaMiddleware(PulseOptions options) : HandleInertiaRequests
{
    public override string? Version(Request request) => "m28-pulse-v1";

    public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
        => (_, model) => RenderRootHtml(model.Page.ToScriptJson(), "/" + options.Path.Trim('/'));

    private static Response RenderRootHtml(string pageJson, string basePath)
    {
        var safeBase = WebUtility.HtmlEncode(basePath);
        var safeJson = pageJson.Replace("</", "<\\/", StringComparison.Ordinal);
        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1" />
                <title>LaraNet Pulse</title>
                <link rel="stylesheet" href="{{safeBase}}/assets/pulse.css" />
            </head>
            <body>
                <script type="application/json" data-page="app">{{safeJson}}</script>
                <div id="app"></div>
                <script type="module" src="{{safeBase}}/assets/pulse.js"></script>
            </body>
            </html>
            """;

        return Response.Html(html, 200)
            .WithHeader("X-Content-Type-Options", "nosniff")
            .WithHeader("X-Frame-Options", "DENY");
    }
}
