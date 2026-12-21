using System.Text.Json.Nodes;
using LaraNet.Pulse.Storage;

namespace LaraNet.Pulse.Cards;

/// <summary>
/// Resolves JSON payloads for all 9 built-in Laravel Pulse cards plus registered custom <see cref="IPulseCard"/> cards.
/// </summary>
public sealed class PulseCardProvider(Pulse pulse)
{
    public static readonly string[] BuiltInCards =
    [
        "servers",
        "usage",
        "queues",
        "cache",
        "slow-queries",
        "exceptions",
        "slow-requests",
        "slow-jobs",
        "slow-outgoing-requests",
    ];

    public async Task<JsonObject> ResolveAllAsync(PulsePeriod period, CancellationToken ct = default, string? usageType = null)
    {
        var cards = new JsonObject();
        foreach (var name in BuiltInCards)
            cards[name] = await ResolveCardAsync(name, period, name == "usage" ? usageType : null, null, ct).ConfigureAwait(false);

        var custom = new JsonArray();
        foreach (var card in pulse.Cards)
        {
            custom.Add((JsonNode)new JsonObject
            {
                ["name"] = card.Name,
                ["title"] = card.Title,
                ["data"] = await card.ResolveAsync(pulse.Storage, period, ct).ConfigureAwait(false),
            });
        }

        return new JsonObject
        {
            ["period"] = period.Slug,
            ["period_label"] = period.Label,
            ["cards"] = cards,
            ["custom_cards"] = custom,
        };
    }

    public async Task<JsonObject?> ResolveCardAsync(
        string cardName,
        PulsePeriod period,
        string? type = null,
        string? orderBy = null,
        CancellationToken ct = default)
    {
        var storage = pulse.Storage;
        switch (cardName.ToLowerInvariant())
        {
            case "servers":
                return await ResolveServersAsync(storage, period, ct).ConfigureAwait(false);
            case "usage":
                return await ResolveUsageAsync(storage, period, type ?? "requests", ct).ConfigureAwait(false);
            case "queues":
                return await ResolveQueuesAsync(storage, period, ct).ConfigureAwait(false);
            case "cache":
                return await ResolveCacheAsync(storage, period, ct).ConfigureAwait(false);
            case "slow-queries":
                return await ResolveSlowQueriesAsync(storage, period, orderBy ?? "slowest", ct).ConfigureAwait(false);
            case "exceptions":
                return await ResolveExceptionsAsync(storage, period, orderBy ?? "count", ct).ConfigureAwait(false);
            case "slow-requests":
                return await ResolveSlowRequestsAsync(storage, period, orderBy ?? "slowest", ct).ConfigureAwait(false);
            case "slow-jobs":
                return await ResolveSlowJobsAsync(storage, period, orderBy ?? "slowest", ct).ConfigureAwait(false);
            case "slow-outgoing-requests":
                return await ResolveSlowOutgoingAsync(storage, period, orderBy ?? "slowest", ct).ConfigureAwait(false);
            default:
                var custom = pulse.Cards.FirstOrDefault(c => string.Equals(c.Name, cardName, StringComparison.OrdinalIgnoreCase));
                return custom is null ? null : await custom.ResolveAsync(storage, period, ct).ConfigureAwait(false);
        }
    }

    private static async Task<JsonObject> ResolveServersAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct)
    {
        var values = await storage.ValuesAsync("system", null, ct).ConfigureAwait(false);
        var graphs = await storage.GraphAsync(["cpu", "memory"], "avg", period, ct).ConfigureAwait(false);

        var servers = new JsonArray();
        foreach (var (slug, stored) in values)
        {
            JsonObject? parsed = null;
            try { parsed = JsonNode.Parse(stored.Value) as JsonObject; } catch { }

            var cpuSeries = new JsonArray();
            var memSeries = new JsonArray();
            if (graphs.TryGetValue(slug, out var byType))
            {
                if (byType.TryGetValue("cpu", out var cpuPts))
                    foreach (var pt in cpuPts) cpuSeries.Add((JsonNode)new JsonObject { ["t"] = pt.Key, ["v"] = pt.Value });
                if (byType.TryGetValue("memory", out var memPts))
                    foreach (var pt in memPts) memSeries.Add((JsonNode)new JsonObject { ["t"] = pt.Key, ["v"] = pt.Value });
            }

            servers.Add((JsonNode)new JsonObject
            {
                ["slug"] = slug,
                ["name"] = parsed?["name"]?.GetValue<string>() ?? slug,
                ["cpu"] = parsed?["cpu"]?.GetValue<int>() ?? 0,
                ["memory_used"] = parsed?["memory_used"]?.GetValue<long>() ?? 0,
                ["memory_total"] = parsed?["memory_total"]?.GetValue<long>() ?? 0,
                ["storage"] = parsed?["storage"]?.DeepClone() ?? new JsonArray(),
                ["updated_at"] = stored.Timestamp,
                ["cpu_graph"] = cpuSeries,
                ["memory_graph"] = memSeries,
            });
        }

        return new JsonObject { ["servers"] = servers };
    }

    private async Task<JsonObject> ResolveUsageAsync(IPulseStorage storage, PulsePeriod period, string tab, CancellationToken ct)
    {
        var metricType = tab switch
        {
            "slow_requests" => "slow_user_request",
            "jobs" => "user_job",
            _ => "user_request",
        };

        var rows = await storage.AggregateAsync(metricType, ["count"], period, "count", "desc", 10, ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.Key).ToList();
        var users = await pulse.ResolveUsersAsync(ids, ct).ConfigureAwait(false);

        var items = new JsonArray();
        foreach (var row in rows)
        {
            var u = users.TryGetValue(row.Key, out var found) ? found : new PulseUser(row.Key, $"User #{row.Key}");
            items.Add((JsonNode)new JsonObject
            {
                ["id"] = u.Id,
                ["name"] = u.Name,
                ["extra"] = u.Extra,
                ["avatar"] = u.Avatar,
                ["count"] = (long)row.Aggregates.GetValueOrDefault("count"),
            });
        }

        return new JsonObject { ["type"] = tab, ["items"] = items };
    }

    private static async Task<JsonObject> ResolveQueuesAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct)
    {
        string[] types = ["queued", "processing", "processed", "released", "failed"];
        var graphs = await storage.GraphAsync(types, "count", period, ct).ConfigureAwait(false);
        var totals = await storage.AggregateTypesAsync(types, "count", period, "queued", "desc", 50, ct).ConfigureAwait(false);

        var queues = new JsonArray();
        foreach (var row in totals)
        {
            var series = new JsonObject();
            if (graphs.TryGetValue(row.Key, out var byType))
            {
                foreach (var t in types)
                {
                    var pts = new JsonArray();
                    if (byType.TryGetValue(t, out var dict))
                        foreach (var kv in dict) pts.Add((JsonNode)new JsonObject { ["t"] = kv.Key, ["v"] = kv.Value });
                    series[t] = pts;
                }
            }

            queues.Add((JsonNode)new JsonObject
            {
                ["queue"] = row.Key,
                ["queued"] = (long)row.Aggregates.GetValueOrDefault("queued"),
                ["processing"] = (long)row.Aggregates.GetValueOrDefault("processing"),
                ["processed"] = (long)row.Aggregates.GetValueOrDefault("processed"),
                ["released"] = (long)row.Aggregates.GetValueOrDefault("released"),
                ["failed"] = (long)row.Aggregates.GetValueOrDefault("failed"),
                ["graph"] = series,
            });
        }

        return new JsonObject { ["queues"] = queues };
    }

    private static async Task<JsonObject> ResolveCacheAsync(IPulseStorage storage, PulsePeriod period, CancellationToken ct)
    {
        string[] types = ["cache_hit", "cache_miss"];
        var totals = await storage.AggregateTotalAsync(types, "count", period, ct).ConfigureAwait(false);
        var hits = (long)totals.GetValueOrDefault("cache_hit");
        var misses = (long)totals.GetValueOrDefault("cache_miss");
        var rate = hits + misses > 0 ? Math.Round(100.0 * hits / (hits + misses), 1) : 0.0;

        var rows = await storage.AggregateTypesAsync(types, "count", period, "cache_hit", "desc", 50, ct).ConfigureAwait(false);
        var keys = new JsonArray();
        foreach (var r in rows)
        {
            var h = (long)r.Aggregates.GetValueOrDefault("cache_hit");
            var m = (long)r.Aggregates.GetValueOrDefault("cache_miss");
            keys.Add((JsonNode)new JsonObject
            {
                ["key"] = r.Key,
                ["hits"] = h,
                ["misses"] = m,
                ["hit_rate"] = h + m > 0 ? Math.Round(100.0 * h / (h + m), 1) : 0.0,
            });
        }

        return new JsonObject
        {
            ["hits"] = hits,
            ["misses"] = misses,
            ["hit_rate"] = rate,
            ["keys"] = keys,
        };
    }

    private static async Task<JsonObject> ResolveSlowQueriesAsync(IPulseStorage storage, PulsePeriod period, string orderBy, CancellationToken ct)
    {
        var sort = string.Equals(orderBy, "count", StringComparison.OrdinalIgnoreCase) ? "count" : "max";
        var rows = await storage.AggregateAsync("slow_query", ["max", "count"], period, sort, "desc", 50, ct).ConfigureAwait(false);
        var items = new JsonArray();
        foreach (var r in rows)
        {
            var (sql, loc) = ParsePairKey(r.Key);
            items.Add((JsonNode)new JsonObject
            {
                ["sql"] = sql,
                ["location"] = loc,
                ["slowest"] = r.Aggregates.GetValueOrDefault("max"),
                ["count"] = (long)r.Aggregates.GetValueOrDefault("count"),
            });
        }
        return new JsonObject { ["order_by"] = orderBy, ["items"] = items };
    }

    private static async Task<JsonObject> ResolveExceptionsAsync(IPulseStorage storage, PulsePeriod period, string orderBy, CancellationToken ct)
    {
        var sort = string.Equals(orderBy, "latest", StringComparison.OrdinalIgnoreCase) ? "max" : "count";
        var rows = await storage.AggregateAsync("exception", ["max", "count"], period, sort, "desc", 50, ct).ConfigureAwait(false);
        var items = new JsonArray();
        foreach (var r in rows)
        {
            var (cls, loc) = ParsePairKey(r.Key);
            items.Add((JsonNode)new JsonObject
            {
                ["class"] = cls,
                ["location"] = loc,
                ["latest"] = (long)r.Aggregates.GetValueOrDefault("max"),
                ["count"] = (long)r.Aggregates.GetValueOrDefault("count"),
            });
        }
        return new JsonObject { ["order_by"] = orderBy, ["items"] = items };
    }

    private static async Task<JsonObject> ResolveSlowRequestsAsync(IPulseStorage storage, PulsePeriod period, string orderBy, CancellationToken ct)
    {
        var sort = string.Equals(orderBy, "count", StringComparison.OrdinalIgnoreCase) ? "count" : "max";
        var rows = await storage.AggregateAsync("slow_request", ["max", "count"], period, sort, "desc", 50, ct).ConfigureAwait(false);
        var items = new JsonArray();
        foreach (var r in rows)
        {
            var (method, uri, action) = ParseTripleKey(r.Key);
            items.Add((JsonNode)new JsonObject
            {
                ["method"] = method,
                ["uri"] = uri,
                ["action"] = action,
                ["slowest"] = r.Aggregates.GetValueOrDefault("max"),
                ["count"] = (long)r.Aggregates.GetValueOrDefault("count"),
            });
        }
        return new JsonObject { ["order_by"] = orderBy, ["items"] = items };
    }

    private static async Task<JsonObject> ResolveSlowJobsAsync(IPulseStorage storage, PulsePeriod period, string orderBy, CancellationToken ct)
    {
        var sort = string.Equals(orderBy, "count", StringComparison.OrdinalIgnoreCase) ? "count" : "max";
        var rows = await storage.AggregateAsync("slow_job", ["max", "count"], period, sort, "desc", 50, ct).ConfigureAwait(false);
        var items = new JsonArray();
        foreach (var r in rows)
        {
            items.Add((JsonNode)new JsonObject
            {
                ["job"] = r.Key,
                ["slowest"] = r.Aggregates.GetValueOrDefault("max"),
                ["count"] = (long)r.Aggregates.GetValueOrDefault("count"),
            });
        }
        return new JsonObject { ["order_by"] = orderBy, ["items"] = items };
    }

    private static async Task<JsonObject> ResolveSlowOutgoingAsync(IPulseStorage storage, PulsePeriod period, string orderBy, CancellationToken ct)
    {
        var sort = string.Equals(orderBy, "count", StringComparison.OrdinalIgnoreCase) ? "count" : "max";
        var rows = await storage.AggregateAsync("slow_outgoing_request", ["max", "count"], period, sort, "desc", 50, ct).ConfigureAwait(false);
        var items = new JsonArray();
        foreach (var r in rows)
        {
            var (method, uri) = ParsePairKey(r.Key);
            items.Add((JsonNode)new JsonObject
            {
                ["method"] = method,
                ["uri"] = uri,
                ["slowest"] = r.Aggregates.GetValueOrDefault("max"),
                ["count"] = (long)r.Aggregates.GetValueOrDefault("count"),
            });
        }
        return new JsonObject { ["order_by"] = orderBy, ["items"] = items };
    }

    private static (string A, string B) ParsePairKey(string key)
    {
        try
        {
            if (JsonNode.Parse(key) is JsonArray arr && arr.Count >= 2)
                return (arr[0]?.GetValue<string>() ?? string.Empty, arr[1]?.GetValue<string>() ?? string.Empty);
        }
        catch { }
        return (key, string.Empty);
    }

    private static (string A, string B, string C) ParseTripleKey(string key)
    {
        try
        {
            if (JsonNode.Parse(key) is JsonArray arr && arr.Count >= 3)
                return (
                    arr[0]?.GetValue<string>() ?? string.Empty,
                    arr[1]?.GetValue<string>() ?? string.Empty,
                    arr[2]?.GetValue<string>() ?? string.Empty);
        }
        catch { }
        return ("GET", key, string.Empty);
    }
}
