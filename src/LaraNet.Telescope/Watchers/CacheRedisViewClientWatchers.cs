using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Core.Views;
using LaraNet.Telescope.Recording;

namespace LaraNet.Telescope.Watchers;

/// <summary>Watches cache hits, misses, writes, and forgets via M13 <c>CacheEvents</c>.</summary>
public sealed class CacheWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Cache.Enabled)
            return;

        var cOpts = telescope.Options.Watchers.Cache;

        events.Listen<CacheHit>(e =>
        {
            if (!telescope.IsRecording || GlobMatcher.MatchesAny(cOpts.Ignore, e.Key))
                return;
            RecordCache(telescope, "hit", e.Key, GlobMatcher.MatchesAny(cOpts.Hidden, e.Key) ? TelescopeScrubber.Mask : e.Value, null);
        });

        events.Listen<CacheMissed>(e =>
        {
            if (!telescope.IsRecording || GlobMatcher.MatchesAny(cOpts.Ignore, e.Key))
                return;
            RecordCache(telescope, "missed", e.Key, null, null);
        });

        events.Listen<KeyWritten>(e =>
        {
            if (!telescope.IsRecording || GlobMatcher.MatchesAny(cOpts.Ignore, e.Key))
                return;
            RecordCache(telescope, "set", e.Key, GlobMatcher.MatchesAny(cOpts.Hidden, e.Key) ? TelescopeScrubber.Mask : e.Value, e.Seconds);
        });

        events.Listen<KeyForgotten>(e =>
        {
            if (!telescope.IsRecording || GlobMatcher.MatchesAny(cOpts.Ignore, e.Key))
                return;
            RecordCache(telescope, "forget", e.Key, null, null);
        });
    }

    private static void RecordCache(Telescope telescope, string type, string key, string? value, int? expiration)
    {
        var content = new JsonObject
        {
            ["type"] = type,
            ["key"] = key,
            ["value"] = value,
            ["expiration"] = expiration,
            ["hostname"] = Environment.MachineName,
        };
        telescope.Record(IncomingEntry.Make(EntryType.Cache, content));
    }

    public void Dispose() { }
}

/// <summary>Watches Redis commands via <see cref="RedisCommandObserver"/>.</summary>
public sealed class RedisWatcher : ITelescopeWatcher
{
    private IDisposable? _subscription;

    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Redis)
            return;

        _subscription = RedisCommandObserver.Subscribe(e =>
        {
            if (!telescope.IsRecording)
                return;

            var content = new JsonObject
            {
                ["connection"] = e.ConnectionName,
                ["command"] = e.Command,
                ["time"] = Math.Round(e.Duration.TotalMilliseconds, 2),
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Redis, content));
        });
    }

    public void Dispose() => _subscription?.Dispose();
}

/// <summary>Watches Blade and Inertia view renders via <see cref="ViewRenderer.Rendered"/>.</summary>
public sealed class ViewWatcher : ITelescopeWatcher
{
    private Action<ViewRendered>? _handler;

    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.View)
            return;

        _handler = e =>
        {
            if (!telescope.IsRecording)
                return;

            // Ignore Telescope's own Inertia views.
            if (e.Name.StartsWith("Telescope/", StringComparison.Ordinal))
                return;

            var dataKeys = new JsonArray();
            foreach (var k in e.DataKeys)
                dataKeys.Add((JsonNode?)JsonValue.Create(k));

            var content = new JsonObject
            {
                ["name"] = e.Name,
                ["path"] = e.Path ?? string.Empty,
                ["data"] = dataKeys,
                ["composers"] = new JsonArray(),
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.View, content).WithTag(e.Name));
        };

        ViewRenderer.Rendered += _handler;
    }

    public void Dispose()
    {
        if (_handler is not null)
            ViewRenderer.Rendered -= _handler;
    }
}

/// <summary>
/// Watches outgoing HTTP client requests via existing <see cref="RequestSending"/>,
/// <see cref="ResponseReceived"/>, and <see cref="ConnectionFailed"/> events
/// (measuring duration via <see cref="ConditionalWeakTable{TKey, TValue}"/> without touching <c>PendingRequest</c>).
/// </summary>
public sealed class ClientRequestWatcher : ITelescopeWatcher
{
    private sealed class StartStamp(long timestamp)
    {
        public long Timestamp { get; } = timestamp;
    }

    private readonly ConditionalWeakTable<ClientRequest, StartStamp> _starts = new();

    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.ClientRequest.Enabled)
            return;

        var cOpts = telescope.Options.Watchers.ClientRequest;

        events.Listen<RequestSending>(e =>
        {
            if (!telescope.IsRecording)
                return;
            _starts.AddOrUpdate(e.Request, new StartStamp(Stopwatch.GetTimestamp()));
        });

        events.Listen<ResponseReceived>(e =>
        {
            if (!telescope.IsRecording)
                return;

            if (ShouldIgnoreHost(e.Request.Url, cOpts.IgnoreHosts))
                return;

            var durationMs = _starts.TryGetValue(e.Request, out var stamp)
                ? Math.Round(Stopwatch.GetElapsedTime(stamp.Timestamp).TotalMilliseconds, 2)
                : 0.0;

            var maxBytes = Math.Max(1, cOpts.SizeLimitKb) * 1024;
            var reqHeaders = FlattenHeaders(e.Request.Headers());
            var respHeaders = FlattenHeaders(e.Response.Headers());

            var content = new JsonObject
            {
                ["method"] = e.Request.Method,
                ["uri"] = e.Request.Url,
                ["headers"] = telescope.Scrubber.ScrubHeaders(reqHeaders),
                ["payload"] = telescope.Scrubber.ScrubJsonPayload(e.Request.Body(), maxBytes, isResponse: false),
                ["response_status"] = e.Response.Status,
                ["response_headers"] = telescope.Scrubber.ScrubHeaders(respHeaders),
                ["response"] = telescope.Scrubber.ScrubJsonPayload(e.Response.Body(), maxBytes, isResponse: true),
                ["duration"] = durationMs,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.ClientRequest, content));
        });

        events.Listen<ConnectionFailed>(e =>
        {
            if (!telescope.IsRecording)
                return;

            if (ShouldIgnoreHost(e.Request.Url, cOpts.IgnoreHosts))
                return;

            var durationMs = _starts.TryGetValue(e.Request, out var stamp)
                ? Math.Round(Stopwatch.GetElapsedTime(stamp.Timestamp).TotalMilliseconds, 2)
                : 0.0;

            var maxBytes = Math.Max(1, cOpts.SizeLimitKb) * 1024;
            var reqHeaders = FlattenHeaders(e.Request.Headers());

            var content = new JsonObject
            {
                ["method"] = e.Request.Method,
                ["uri"] = e.Request.Url,
                ["headers"] = telescope.Scrubber.ScrubHeaders(reqHeaders),
                ["payload"] = telescope.Scrubber.ScrubJsonPayload(e.Request.Body(), maxBytes, isResponse: false),
                ["response_status"] = 0,
                ["response_headers"] = new JsonObject(),
                ["response"] = e.Exception.Message,
                ["duration"] = durationMs,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.ClientRequest, content));
        });
    }

    private static bool ShouldIgnoreHost(string url, HashSet<string> ignored)
    {
        if (ignored.Count == 0)
            return false;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && ignored.Contains(uri.Host);
    }

    private static IEnumerable<KeyValuePair<string, string>> FlattenHeaders(IReadOnlyDictionary<string, string[]> headers)
    {
        foreach (var (k, vals) in headers)
            yield return new KeyValuePair<string, string>(k, string.Join(", ", vals));
    }

    public void Dispose() { }
}
