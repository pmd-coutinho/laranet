using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Telescope.Serialization;
using LaraNet.Telescope.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Telescope.Http;

/// <summary>
/// Maps all Telescope dashboard and JSON API routes onto an <see cref="IRouter"/>.
/// Every route runs under <c>router.Web</c> (session + CSRF verification) AND <see cref="AuthorizeTelescopeMiddleware"/>.
/// </summary>
public static class TelescopeRoutes
{
    private static readonly Dictionary<string, string> ScreenToEntryType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["requests"] = EntryType.Request,
        ["commands"] = EntryType.Command,
        ["schedule"] = EntryType.Schedule,
        ["jobs"] = EntryType.Job,
        ["batches"] = EntryType.Batch,
        ["cache"] = EntryType.Cache,
        ["dumps"] = EntryType.Dump,
        ["events"] = EntryType.Event,
        ["exceptions"] = EntryType.Exception,
        ["gates"] = EntryType.Gate,
        ["logs"] = EntryType.Log,
        ["mail"] = EntryType.Mail,
        ["models"] = EntryType.Model,
        ["notifications"] = EntryType.Notification,
        ["queries"] = EntryType.Query,
        ["redis"] = EntryType.Redis,
        ["views"] = EntryType.View,
        ["client-requests"] = EntryType.ClientRequest,
    };

    /// <summary>Maps Telescope routes under <see cref="TelescopeOptions.Path"/> (default <c>/telescope</c>).</summary>
    public static IRouter MapTelescope(this IRouter router, TelescopeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        var prefix = "/" + (options?.Path ?? "telescope").Trim('/');
        router.Web()
            .Prefix(prefix)
            .Middleware(sp => sp.GetRequiredService<AuthorizeTelescopeMiddleware>())
            .Middleware(sp => sp.GetRequiredService<TelescopeInertiaMiddleware>())
            .Group(g =>
            {
                // Embedded assets (still gate-protected so production with no gate leaks nothing).
                g.Get("/assets/{file}", (sp, req) =>
                {
                    var assets = sp.GetRequiredService<EmbeddedAssetHandler>();
                    var file = req.RouteParam("file") ?? string.Empty;
                    return ValueTask.FromResult(assets.Serve(req, file));
                });

                // JSON API endpoints (POST/PUT/DELETE protected by VerifyCsrfToken from router.Web).
                g.Post("/telescope-api/toggle-recording", (sp, req) =>
                {
                    var telescope = sp.GetRequiredService<Telescope>();
                    var recording = telescope.ToggleRecording();
                    var payload = new TelescopeRecordingStatusResponse
                    {
                        Recording = recording,
                        Status = recording ? "enabled" : "paused",
                    };
                    return ValueTask.FromResult(JsonResponse(payload, TelescopeJsonContext.Default.TelescopeRecordingStatusResponse));
                });

                g.Delete("/telescope-api/entries", async (sp, req) =>
                {
                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    await repo.ClearAsync(req.Aborted).ConfigureAwait(false);
                    var telescope = sp.GetRequiredService<Telescope>();
                    await telescope.RefreshMonitoredTagsAsync(req.Aborted).ConfigureAwait(false);
                    return JsonResponse(new TelescopeStatusMessage { Status = "cleared" }, TelescopeJsonContext.Default.TelescopeStatusMessage);
                });

                g.Get("/telescope-api/monitored-tags", async (sp, req) =>
                {
                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    var tags = await repo.GetMonitoredTagsAsync(req.Aborted).ConfigureAwait(false);
                    return JsonResponse(new TelescopeMonitoredTagsResponse { Tags = [.. tags] }, TelescopeJsonContext.Default.TelescopeMonitoredTagsResponse);
                });

                g.Post("/telescope-api/monitored-tags", async (sp, req) =>
                {
                    var tag = await ReadTagFromBodyAsync(req).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(tag))
                        return Response.Text("Tag is required", 422);

                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    await repo.MonitorTagAsync(tag, req.Aborted).ConfigureAwait(false);
                    var telescope = sp.GetRequiredService<Telescope>();
                    await telescope.RefreshMonitoredTagsAsync(req.Aborted).ConfigureAwait(false);
                    return JsonResponse(new TelescopeStatusMessage { Status = "ok" }, TelescopeJsonContext.Default.TelescopeStatusMessage);
                });

                g.Post("/telescope-api/monitored-tags/delete", async (sp, req) =>
                {
                    var tag = await ReadTagFromBodyAsync(req).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(tag))
                        return Response.Text("Tag is required", 422);

                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    await repo.StopMonitoringTagAsync(tag, req.Aborted).ConfigureAwait(false);
                    var telescope = sp.GetRequiredService<Telescope>();
                    await telescope.RefreshMonitoredTagsAsync(req.Aborted).ConfigureAwait(false);
                    return JsonResponse(new TelescopeStatusMessage { Status = "ok" }, TelescopeJsonContext.Default.TelescopeStatusMessage);
                });

                g.Put("/telescope-api/exceptions/{id}", async (sp, req) =>
                {
                    if (!Guid.TryParse(req.RouteParam("id"), out var uuid))
                        return Response.NotFound("Invalid entry ID");

                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    var updated = await repo.ResolveExceptionAsync(uuid, DateTimeOffset.UtcNow, req.Aborted).ConfigureAwait(false);
                    if (!updated)
                        return Response.NotFound("Exception entry not found");

                    return JsonResponse(new TelescopeStatusMessage { Status = "resolved" }, TelescopeJsonContext.Default.TelescopeStatusMessage);
                });

                // Sandboxed mail HTML preview with strict CSP (no scripts, no external resources).
                g.Get("/telescope-api/mail/{id}/preview", async (sp, req) =>
                {
                    if (!Guid.TryParse(req.RouteParam("id"), out var uuid))
                        return Response.NotFound("Invalid entry ID");

                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    var entry = await repo.FindAsync(uuid, req.Aborted).ConfigureAwait(false);
                    if (entry is null || entry.Type != EntryType.Mail)
                        return Response.NotFound("Mail entry not found");

                    var html = entry.Content["html"]?.GetValue<string>() ?? string.Empty;
                    return Response.Html(html, 200)
                        .WithHeader("Content-Security-Policy", "default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; img-src data:; frame-ancestors 'self'")
                        .WithHeader("X-Content-Type-Options", "nosniff");
                });

                // Raw .eml download.
                g.Get("/telescope-api/mail/{id}/download", async (sp, req) =>
                {
                    if (!Guid.TryParse(req.RouteParam("id"), out var uuid))
                        return Response.NotFound("Invalid entry ID");

                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    var entry = await repo.FindAsync(uuid, req.Aborted).ConfigureAwait(false);
                    if (entry is null || entry.Type != EntryType.Mail)
                        return Response.NotFound("Mail entry not found");

                    var raw = entry.Content["raw"]?.GetValue<string>() ?? string.Empty;
                    return Response.Utf8(System.Text.Encoding.UTF8.GetBytes(raw), "message/rfc822", 200)
                        .WithHeader("Content-Disposition", $"attachment; filename=\"mail-{uuid:D}.eml\"")
                        .WithHeader("X-Content-Type-Options", "nosniff");
                });

                // Entry list & detail endpoints for all 18 watcher types.
                g.Post("/telescope-api/{screen}", async (sp, req) =>
                {
                    var screen = req.RouteParam("screen") ?? string.Empty;
                    if (!ScreenToEntryType.TryGetValue(screen, out var entryType))
                        return Response.NotFound("Unknown Telescope screen");

                    var query = await ReadQueryOptionsAsync(req).ConfigureAwait(false);
                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    var telescope = sp.GetRequiredService<Telescope>();
                    var entries = await repo.GetAsync(entryType, query, req.Aborted).ConfigureAwait(false);

                    var resp = new TelescopeListResponse
                    {
                        Entries = entries.Select(ToDto).ToList(),
                        Status = telescope.IsRecording ? "enabled" : (telescope.IsPaused ? "paused" : "disabled"),
                    };
                    return JsonResponse(resp, TelescopeJsonContext.Default.TelescopeListResponse);
                });

                g.Get("/telescope-api/{screen}/{id}", async (sp, req) =>
                {
                    var screen = req.RouteParam("screen") ?? string.Empty;
                    if (!ScreenToEntryType.TryGetValue(screen, out var expectedEntryType))
                        return Response.NotFound("Unknown Telescope screen");
                    if (!Guid.TryParse(req.RouteParam("id"), out var uuid))
                        return Response.NotFound("Invalid entry ID");

                    var repo = sp.GetRequiredService<IEntriesRepository>();
                    var entry = await repo.FindAsync(uuid, req.Aborted).ConfigureAwait(false);
                    if (entry is null || !string.Equals(entry.Type, expectedEntryType, StringComparison.Ordinal))
                        return Response.NotFound("Entry not found");

                    var batch = await repo.GetBatchAsync(entry.BatchId, req.Aborted).ConfigureAwait(false);
                    var resp = new TelescopeDetailResponse
                    {
                        Entry = ToDto(entry),
                        Batch = batch.Select(ToDto).ToList(),
                    };
                    return JsonResponse(resp, TelescopeJsonContext.Default.TelescopeDetailResponse);
                });

                // Inertia dashboard screens (19 screens: 18 watchers + monitoring).
                g.Get("/", (sp, req) => RenderDashboardAsync(sp, req, "requests", null));
                g.Get("/{screen}", (sp, req) => RenderDashboardAsync(sp, req, req.RouteParam("screen") ?? "requests", null));
                g.Get("/{screen}/{id}", (sp, req) => RenderDashboardAsync(sp, req, req.RouteParam("screen") ?? "requests", req.RouteParam("id")));
            });

        return router;
    }

    private static ValueTask<Response> RenderDashboardAsync(IServiceProvider sp, Request req, string screen, string? entryId)
    {
        var telescope = sp.GetRequiredService<Telescope>();
        var env = sp.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();

        var props = new InertiaProps();
        props.Add("path", telescope.Options.Path.Trim('/'));
        props.Add("screen", screen);
        props.Add("entryId", entryId ?? string.Empty);
        props.Add("recording", telescope.IsRecording);
        props.Add("nightMode", telescope.Options.NightMode);
        props.Add("environment", env);
        props.Add("csrfToken", req.IsWeb() ? req.Session().Token : string.Empty);

        return Inertia.Render(req, "Telescope/Dashboard", props);
    }

    private static async Task<EntryQueryOptions> ReadQueryOptionsAsync(Request req)
    {
        var options = new EntryQueryOptions();
        var body = await ReadJsonBodyAsync(req).ConfigureAwait(false);
        if (body is not null)
        {
            if (body["before"] is { } b && long.TryParse(b.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var before))
                options.BeforeSequence = before;
            if (body["take"] is { } t && int.TryParse(t.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var take))
                options.Limit = take;
            if (body["tag"] is { } tag && !string.IsNullOrWhiteSpace(tag.ToString()))
                options.Tag = tag.ToString();
            if (body["family_hash"] is { } fh && !string.IsNullOrWhiteSpace(fh.ToString()))
                options.FamilyHash = fh.ToString();
        }
        else if (req.Raw?.Query is { Count: > 0 } q)
        {
            if (q.TryGetValue("before", out var b) && long.TryParse(b.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var before))
                options.BeforeSequence = before;
            if (q.TryGetValue("take", out var t) && int.TryParse(t.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var take))
                options.Limit = take;
            if (q.TryGetValue("tag", out var tag) && !string.IsNullOrWhiteSpace(tag.ToString()))
                options.Tag = tag.ToString();
            if (q.TryGetValue("family_hash", out var fh) && !string.IsNullOrWhiteSpace(fh.ToString()))
                options.FamilyHash = fh.ToString();
        }

        return options;
    }

    private static async Task<string?> ReadTagFromBodyAsync(Request req)
    {
        var body = await ReadJsonBodyAsync(req).ConfigureAwait(false);
        if (body?["tag"] is { } t)
            return t.ToString();
        if (req.Raw is { HasFormContentType: true } raw && raw.Form.TryGetValue("tag", out var formTag))
            return formTag.ToString();
        return null;
    }

    private static async Task<JsonObject?> ReadJsonBodyAsync(Request req)
    {
        if (req.Raw?.Body is null)
            return null;
        if (!req.Raw.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) ?? true)
            return null;
        try
        {
            using var reader = new StreamReader(req.Raw.Body, leaveOpen: true);
            var text = await reader.ReadToEndAsync(req.Aborted).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                return null;
            return JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static Response JsonResponse<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return Response.Utf8(bytes, "application/json; charset=utf-8", 200)
            .WithHeader("X-Content-Type-Options", "nosniff");
    }

    internal static TelescopeEntryDto ToDto(EntryResult e) => new()
    {
        Sequence = e.Sequence,
        Id = e.Uuid.ToString("D"),
        BatchId = e.BatchId.ToString("D"),
        Type = e.Type,
        FamilyHash = e.FamilyHash,
        Content = e.Content,
        Tags = e.Tags,
        CreatedAt = e.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        Occurrences = e.Occurrences,
    };
}
