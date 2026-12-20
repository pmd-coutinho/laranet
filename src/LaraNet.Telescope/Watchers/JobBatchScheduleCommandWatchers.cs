using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LaraNet.Core.Cli;
using LaraNet.Core.Events;
using LaraNet.Core.Queue.Events;
using LaraNet.Core.Scheduling;
using LaraNet.Telescope.Recording;

namespace LaraNet.Telescope.Watchers;

/// <summary>
/// Watches queued jobs (<see cref="JobQueued"/>, <see cref="JobProcessing"/>, <see cref="JobProcessed"/>,
/// <see cref="JobFailed"/>), updating pending entries to <c>processed</c> or <c>failed</c>.
/// </summary>
public sealed class JobWatcher : ITelescopeWatcher
{
    private readonly ConcurrentDictionary<string, Guid> _pendingEntryUuids = new(StringComparer.Ordinal);

    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Job)
            return;

        events.Listen<JobQueued>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var jobName = e.Job.GetType().FullName ?? e.Job.GetType().Name;
            var content = new JsonObject
            {
                ["status"] = "pending",
                ["connection"] = e.ConnectionName,
                ["queue"] = e.Queue,
                ["name"] = jobName,
                ["tries"] = e.Job.Tries,
                ["timeout"] = e.Job.Timeout,
                ["data"] = e.Payload,
                ["hostname"] = Environment.MachineName,
            };

            var entry = IncomingEntry.Make(EntryType.Job, content).WithTag(jobName);
            if (!string.IsNullOrEmpty(e.Id))
                _pendingEntryUuids[e.Id] = entry.Uuid;

            telescope.Record(entry);
        });

        events.Listen<JobProcessing>(e =>
        {
            if (!telescope.IsRecording)
                return;
            TelescopeBatchContext.StartBatch();
        });

        events.Listen<JobProcessed>(e =>
        {
            try
            {
                if (!telescope.IsRecording)
                    return;

                if (!string.IsNullOrEmpty(e.Job.Uuid) && _pendingEntryUuids.TryRemove(e.Job.Uuid, out var uuid))
                {
                    telescope.RecordUpdate(new EntryUpdate
                    {
                        Uuid = uuid,
                        Type = EntryType.Job,
                        Changes = new JsonObject { ["status"] = "processed" },
                    });
                }
                else
                {
                    var content = new JsonObject
                    {
                        ["status"] = "processed",
                        ["connection"] = e.ConnectionName,
                        ["queue"] = e.Job.Queue,
                        ["name"] = e.Job.ResolveName(),
                        ["hostname"] = Environment.MachineName,
                    };
                    telescope.Record(IncomingEntry.Make(EntryType.Job, content).WithTag(e.Job.ResolveName()));
                }
            }
            finally
            {
                TelescopeBatchContext.CompleteCurrentBatch();
            }
        });

        events.Listen<JobFailed>(e =>
        {
            try
            {
                if (!telescope.IsRecording)
                    return;

                var exObj = new JsonObject
                {
                    ["class"] = e.Exception.GetType().FullName ?? e.Exception.GetType().Name,
                    ["message"] = e.Exception.Message,
                    ["trace"] = e.Exception.StackTrace ?? string.Empty,
                };

                if (!string.IsNullOrEmpty(e.Job.Uuid) && _pendingEntryUuids.TryRemove(e.Job.Uuid, out var uuid))
                {
                    telescope.RecordUpdate(new EntryUpdate
                    {
                        Uuid = uuid,
                        Type = EntryType.Job,
                        Changes = new JsonObject
                        {
                            ["status"] = "failed",
                            ["exception"] = exObj,
                        },
                    });
                }
                else
                {
                    var content = new JsonObject
                    {
                        ["status"] = "failed",
                        ["connection"] = e.ConnectionName,
                        ["queue"] = e.Job.Queue,
                        ["name"] = e.Job.ResolveName(),
                        ["exception"] = exObj,
                        ["hostname"] = Environment.MachineName,
                    };
                    telescope.Record(IncomingEntry.Make(EntryType.Job, content).WithTag(e.Job.ResolveName()));
                }
            }
            finally
            {
                TelescopeBatchContext.CompleteCurrentBatch();
            }
        });
    }

    public void Dispose() => _pendingEntryUuids.Clear();
}

/// <summary>Watches dispatched job batches via <see cref="BatchDispatched"/>.</summary>
public sealed class BatchWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Batch)
            return;

        events.Listen<BatchDispatched>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var b = e.Batch;
            var content = new JsonObject
            {
                ["id"] = b.Id,
                ["name"] = b.Name ?? string.Empty,
                ["totalJobs"] = b.TotalJobs,
                ["pendingJobs"] = b.PendingJobs,
                ["failedJobs"] = b.FailedJobs,
                ["allowsFailures"] = b.AllowsFailures(),
                ["createdAt"] = b.CreatedAt.ToString("O"),
                ["cancelledAt"] = b.CancelledAt?.ToString("O"),
                ["finishedAt"] = b.FinishedAt?.ToString("O"),
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Batch, content).WithTag(b.Id));
        });
    }

    public void Dispose() { }
}

/// <summary>Watches scheduled tasks via <see cref="ScheduledTaskFinished"/> and <see cref="ScheduledTaskFailed"/>.</summary>
public sealed class ScheduleWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Schedule)
            return;

        events.Listen<ScheduledTaskFinished>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var content = new JsonObject
            {
                ["command"] = e.Task.Command ?? e.Task.Description ?? "Closure",
                ["description"] = e.Task.Description ?? string.Empty,
                ["expression"] = e.Task.Expression,
                ["timezone"] = e.Task.Timezone ?? "UTC",
                ["runtime"] = Math.Round(e.Runtime, 2),
                ["output"] = string.Empty,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Schedule, content));
        });

        events.Listen<ScheduledTaskFailed>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var content = new JsonObject
            {
                ["command"] = e.Task.Command ?? e.Task.Description ?? "Closure",
                ["description"] = e.Task.Description ?? string.Empty,
                ["expression"] = e.Task.Expression,
                ["timezone"] = e.Task.Timezone ?? "UTC",
                ["output"] = e.Exception.Message,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Schedule, content));
        });
    }

    public void Dispose() { }
}

/// <summary>Watches Artisan console commands via <see cref="CommandStarting"/> and <see cref="CommandFinished"/>.</summary>
public sealed class CommandWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Command.Enabled)
            return;

        events.Listen<CommandStarting>(e =>
        {
            if (!telescope.IsRecording)
                return;
            TelescopeBatchContext.StartBatch();
        });

        events.Listen<CommandFinished>(e =>
        {
            try
            {
                if (!telescope.IsRecording)
                    return;

                if (GlobMatcher.MatchesAny(telescope.Options.IgnoreCommands, e.Command) ||
                    GlobMatcher.MatchesAny(telescope.Options.Watchers.Command.Ignore, e.Command))
                    return;

                var scrubber = telescope.Scrubber;
                var argsObj = new JsonObject();
                var optsObj = new JsonObject();
                if (e.Input is not null)
                {
                    foreach (var kv in e.Input.Arguments())
                        argsObj[kv.Key] = telescope.Options.HiddenRequestParameters.Contains(kv.Key)
                            ? TelescopeScrubber.Mask
                            : FormatCommandValue(kv.Value, scrubber);

                    foreach (var kv in e.Input.Options())
                        optsObj[kv.Key] = telescope.Options.HiddenRequestParameters.Contains(kv.Key)
                            ? TelescopeScrubber.Mask
                            : FormatCommandValue(kv.Value, scrubber);
                }

                var content = new JsonObject
                {
                    ["command"] = e.Command,
                    ["exit_code"] = e.ExitCode,
                    ["arguments"] = argsObj,
                    ["options"] = optsObj,
                    ["duration"] = Math.Round(e.Duration.TotalMilliseconds, 2),
                    ["hostname"] = Environment.MachineName,
                };

                telescope.Record(IncomingEntry.Make(EntryType.Command, content).WithTag(e.Command));
            }
            finally
            {
                TelescopeBatchContext.CompleteCurrentBatch();
            }
        });
    }

    private static JsonNode? FormatCommandValue(object? value, TelescopeScrubber scrubber) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        string s => JsonValue.Create(scrubber.ScrubString(s)),
        IEnumerable<string> list => new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(scrubber.ScrubString(x))).ToArray()),
        _ => JsonValue.Create(scrubber.ScrubString(value.ToString() ?? string.Empty)),
    };

    public void Dispose() { }
}
