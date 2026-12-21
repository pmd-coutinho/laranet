using System.Reflection;
using System.Text.Json.Nodes;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Pulse.Cards;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Pulse.Http;

/// <summary>Registers the Pulse dashboard, card JSON APIs, CSRF-protected clear endpoint, and embedded assets.</summary>
public static class PulseRoutes
{
    private static readonly Assembly ResourceAssembly = typeof(PulseRoutes).Assembly;
    private const string ResourcePrefix = "laranet/pulse/dist/";

    public static IRouter MapPulse(this IRouter router, PulseOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        var basePath = "/" + (options?.Path ?? "pulse").Trim('/');

        router.Web()
            .Prefix(basePath)
            .Middleware(sp => sp.GetRequiredService<AuthorizePulseMiddleware>())
            .Middleware(sp => sp.GetRequiredService<PulseInertiaMiddleware>())
            .Group(g =>
            {
                // Embedded static assets (JS/CSS) behind the viewPulse gate, zero CDN.
                g.Get("/assets/{file}", static (_, req) =>
                {
                    var file = req.RouteParam("file") ?? string.Empty;
                    if (string.IsNullOrEmpty(file) || file.Contains("..", StringComparison.Ordinal) || file.Contains('/') || file.Contains('\\'))
                        return ValueTask.FromResult(Response.Text("Not Found", 404));

                    var stream = ResourceAssembly.GetManifestResourceStream(ResourcePrefix + file);
                    if (stream is null)
                        return ValueTask.FromResult(Response.Text("Not Found", 404));

                    using (stream)
                    {
                        using var ms = new MemoryStream();
                        stream.CopyTo(ms);
                        var contentType = file.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
                            ? "text/css; charset=utf-8"
                            : file.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                                ? "application/javascript; charset=utf-8"
                                : "application/octet-stream";

                        var resp = Response.Utf8(ms.ToArray(), contentType, 200)
                            .WithHeader("Cache-Control", "public, max-age=31536000, immutable")
                            .WithHeader("X-Content-Type-Options", "nosniff");
                        return ValueTask.FromResult(resp);
                    }
                });

                // JSON card APIs (all behind viewPulse gate).
                g.Get("/pulse-api/cards", static async (sp, req) =>
                {
                    var pulse = sp.GetRequiredService<Pulse>();
                    var provider = new PulseCardProvider(pulse);
                    var period = PulsePeriod.Parse(req.Query("period"));
                    var usageType = req.Query("usage_type");
                    var payload = await provider.ResolveAllAsync(period, req.Aborted, usageType).ConfigureAwait(false);
                    return JsonResponse(payload.ToJsonString());
                });

                g.Get("/pulse-api/cards/{card}", static async (sp, req) =>
                {
                    var pulse = sp.GetRequiredService<Pulse>();
                    var provider = new PulseCardProvider(pulse);
                    var card = req.RouteParam("card") ?? string.Empty;
                    var period = PulsePeriod.Parse(req.Query("period"));
                    var payload = await provider.ResolveCardAsync(card, period, req.Query("type"), req.Query("order"), req.Aborted).ConfigureAwait(false);
                    if (payload is null)
                        return JsonResponse("""{"message":"Card not found"}""", 404);
                    return JsonResponse(payload.ToJsonString());
                });

                // State-changing endpoint: CSRF-protected by router.Web().
                g.Post("/pulse-api/clear", static async (sp, req) =>
                {
                    var pulse = sp.GetRequiredService<Pulse>();
                    List<string>? types = null;
                    if (req.Raw?.Body is { } bodyStream)
                    {
                        try
                        {
                            using var reader = new StreamReader(bodyStream, leaveOpen: true);
                            var body = await reader.ReadToEndAsync(req.Aborted).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(body) && JsonNode.Parse(body) is JsonObject obj && obj["types"] is JsonArray arr)
                                types = arr.Select(x => x?.GetValue<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList();
                        }
                        catch { }
                    }

                    await pulse.Storage.PurgeAsync(types, req.Aborted).ConfigureAwait(false);
                    return JsonResponse("""{"cleared":true}""");
                });

                // Main Inertia v3 dashboard shell.
                g.Get("/", static async (sp, req) =>
                {
                    var pulse = sp.GetRequiredService<Pulse>();
                    var opts = sp.GetRequiredService<PulseOptions>();
                    var period = PulsePeriod.Parse(req.Query("period"));
                    var provider = new PulseCardProvider(pulse);
                    var initialData = await provider.ResolveAllAsync(period, req.Aborted).ConfigureAwait(false);

                    var csrfToken = req.IsWeb() ? req.Session().Token : string.Empty;
                    var props = new InertiaProps();
                    props.Add("basePath", "/" + opts.Path.Trim('/'));
                    props.Add("period", period.Slug);
                    props.Add("csrfToken", csrfToken);
                    props.Add("initialData", initialData);

                    var resp = await Inertia.Render(req, "Pulse/Dashboard", props).ConfigureAwait(false);
                    return resp
                        .WithHeader("X-Content-Type-Options", "nosniff")
                        .WithHeader("X-Frame-Options", "DENY");
                });
            });

        return router;
    }

    private static Response JsonResponse(string rawJson, int statusCode = 200) =>
        Response.Utf8(System.Text.Encoding.UTF8.GetBytes(rawJson), "application/json; charset=utf-8", statusCode);
}
