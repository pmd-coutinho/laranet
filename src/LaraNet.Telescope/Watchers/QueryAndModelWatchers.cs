using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;

namespace LaraNet.Telescope.Watchers;

/// <summary>
/// Watches SQL queries via <see cref="QueryExecuted"/> (from <c>QueryEventsInterceptor</c>).
/// Tags slow queries with <c>slow</c> and scrubs secret bindings via <see cref="Recording.TelescopeScrubber"/>.
/// </summary>
public sealed class QueryWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Query.Enabled)
            return;

        events.Listen<QueryExecuted>(e =>
        {
            if (!telescope.IsRecording)
                return;

            // Never record Telescope's own storage queries.
            if (e.Sql.Contains("telescope_entries", StringComparison.OrdinalIgnoreCase) ||
                e.Sql.Contains("telescope_monitoring", StringComparison.OrdinalIgnoreCase))
                return;

            if (telescope.Buffer.IsFull)
            {
                telescope.Buffer.RecordDrop();
                return;
            }

            var qOpts = telescope.Options.Watchers.Query;
            var ms = Math.Round(e.Duration.TotalMilliseconds, 2);
            var slow = qOpts.SlowMs > 0 && ms >= qOpts.SlowMs;

            if (!telescope.HasSynchronousEntryCallbacks)
            {
                var batchId = Recording.TelescopeBatchContext.Active?.BatchId ?? Recording.TelescopeBatchContext.CurrentOrCreate();
                telescope.TryEnqueueRawQuery(new Recording.RawQuerySnapshot
                {
                    Uuid = Guid.NewGuid(),
                    BatchId = batchId,
                    CreatedAt = DateTimeOffset.UtcNow,
                    ConnectionName = e.ConnectionName,
                    Sql = e.Sql,
                    Parameters = e.Parameters,
                    DurationMs = ms,
                    Slow = slow,
                    Error = e.Exception?.Message,
                });
                return;
            }

            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(e.Sql)))[..16];
            var bindings = telescope.Scrubber.ScrubQueryBindings(e.Sql, e.Parameters);

            var content = new JsonObject
            {
                ["connection"] = e.ConnectionName,
                ["bindings"] = bindings,
                ["sql"] = e.Sql,
                ["time"] = ms,
                ["slow"] = slow,
                ["hash"] = hash,
                ["hostname"] = Environment.MachineName,
            };

            if (e.Exception is not null)
                content["error"] = e.Exception.Message;

            var entry = IncomingEntry.Make(EntryType.Query, content).WithFamilyHash(hash);
            if (slow)
                entry.WithTag("slow");

            telescope.Record(entry);
        });
    }

    public void Dispose() { }
}

/// <summary>
/// Watches Eloquent/EF Core model write events (<c>eloquent.*</c>) and entity hydrations (<see cref="ModelHydrated"/>).
/// </summary>
public sealed class ModelWatcher : ITelescopeWatcher
{
    private static readonly string[] WriteActions =
    [
        "created", "updated", "deleted", "restored", "trashed", "forceDeleted",
    ];

    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Model.Enabled)
            return;

        events.Listen("eloquent.*", (string eventName, object?[] payload) =>
        {
            if (!telescope.IsRecording)
                return;

            // Event names look like "eloquent.created: App.Models.Post"
            var dotIdx = eventName.IndexOf('.');
            var colonIdx = eventName.IndexOf(':');
            if (dotIdx < 0)
                return;

            var action = colonIdx > dotIdx
                ? eventName[(dotIdx + 1)..colonIdx].Trim()
                : eventName[(dotIdx + 1)..].Trim();

            if (!WriteActions.Contains(action, StringComparer.OrdinalIgnoreCase))
                return;

            var modelObj = payload.Length > 0 ? payload[0] : null;
            var modelName = colonIdx > 0
                ? eventName[(colonIdx + 1)..].Trim()
                : modelObj?.GetType().FullName ?? "Unknown";

            var content = new JsonObject
            {
                ["action"] = action,
                ["model"] = modelName,
                ["hostname"] = Environment.MachineName,
            };

            var entry = IncomingEntry.Make(EntryType.Model, content).WithTag(modelName);
            telescope.Record(entry);
        });

        if (telescope.Options.Watchers.Model.Hydrations)
        {
            events.Listen<ModelHydrated>(e =>
            {
                if (!telescope.IsRecording)
                    return;

                // Ignore Telescope's own entities.
                if (e.ModelName.StartsWith("LaraNet.Telescope.", StringComparison.Ordinal))
                    return;

                telescope.RecordModelHydration(e.ModelName);
            });
        }
    }

    public void Dispose() { }
}
