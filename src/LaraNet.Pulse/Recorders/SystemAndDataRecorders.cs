using System.Collections.Concurrent;
using System.Diagnostics;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Queue.Events;

namespace LaraNet.Pulse.Recorders;

/// <summary>Recorder #3: <c>SlowQueries</c> — records <c>slow_query</c> without bindings and with secret scrubbing.</summary>
public sealed class SlowQueriesRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.SubscribeWithoutDetails<QueryExecuted>(e =>
        {
            var opts = pulse.Options.Recorders.SlowQueries;
            if (_disposed || !opts.Enabled || !pulse.IsRecording)
                return;

            var ms = (long)Math.Round(e.Duration.TotalMilliseconds);
            if (RecorderHelpers.IsDefinitelyFast(ms, opts.ThresholdMs, opts.Thresholds))
                return;

            if (!RecorderHelpers.ShouldSample(opts.SampleRate))
                return;

            if (RecorderHelpers.ShouldIgnore(e.Sql, opts.Ignore))
                return;

            if (opts.Thresholds.Count > 0)
            {
                var threshold = RecorderHelpers.ResolveThreshold(e.Sql, opts.ThresholdMs, opts.Thresholds);
                if (ms < threshold)
                    return;
            }

            var sql = pulse.Scrubber.ScrubSql(e.Sql, opts.MaxQueryLength);
            var location = opts.Location ? e.ConnectionName : string.Empty;
            var key = RecorderHelpers.FormatJsonArrayKey(sql, location);
            pulse.Record("slow_query", key, ms, aggregates: PulseAggregate.Max | PulseAggregate.Count);
        }));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}

/// <summary>Recorder #4: <c>SlowJobs</c> — records <c>slow_job</c> when job execution meets or exceeds threshold.</summary>
public sealed class SlowJobsRecorder : IPulseRecorder
{
    private readonly ConcurrentDictionary<string, long> _starts = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.Subscribe<JobProcessing>(e =>
        {
            if (!_disposed && pulse.Options.Recorders.SlowJobs.Enabled && pulse.IsRecording)
                _starts[e.Job.JobId] = Stopwatch.GetTimestamp();
        }));

        _subscriptions.Add(events.Subscribe<JobProcessed>(e => Complete(pulse, e.Job.JobId, e.Job.ResolveName())));
        _subscriptions.Add(events.Subscribe<JobFailed>(e => Complete(pulse, e.Job.JobId, e.Job.ResolveName())));
    }

    private void Complete(Pulse pulse, string jobId, string displayName)
    {
        if (_disposed || !_starts.TryRemove(jobId, out var started))
            return;

        var opts = pulse.Options.Recorders.SlowJobs;
        if (!opts.Enabled || !pulse.IsRecording)
            return;

        var ms = (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        if (RecorderHelpers.IsDefinitelyFast(ms, opts.ThresholdMs, opts.Thresholds))
            return;

        if (!RecorderHelpers.ShouldSample(opts.SampleRate))
            return;

        if (RecorderHelpers.ShouldIgnore(displayName, opts.Ignore))
            return;

        if (opts.Thresholds.Count > 0)
        {
            var threshold = RecorderHelpers.ResolveThreshold(displayName, opts.ThresholdMs, opts.Thresholds);
            if (ms < threshold)
                return;
        }

        pulse.Record("slow_job", displayName, ms, aggregates: PulseAggregate.Max | PulseAggregate.Count);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
        _starts.Clear();
    }
}

/// <summary>Recorder #6: <c>Exceptions</c> — records <c>exception</c> with class and location.</summary>
public sealed class ExceptionsRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.Subscribe<ExceptionReported>(e =>
        {
            var opts = pulse.Options.Recorders.Exceptions;
            if (_disposed || !opts.Enabled || !pulse.IsRecording || !RecorderHelpers.ShouldSample(opts.SampleRate))
                return;

            var cls = e.Exception.GetType().FullName ?? e.Exception.GetType().Name;
            if (RecorderHelpers.ShouldIgnore(cls, opts.Ignore))
                return;

            var location = opts.Location ? RecorderHelpers.FormatExceptionLocation(e.Exception) : string.Empty;
            var key = RecorderHelpers.FormatJsonArrayKey(cls, location);
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            pulse.Record("exception", key, ts, aggregates: PulseAggregate.Max | PulseAggregate.Count);
        }));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}

/// <summary>Recorder #7: <c>Queues</c> — records <c>queued</c>, <c>processing</c>, <c>processed</c>, <c>released</c>, <c>failed</c>.</summary>
public sealed class QueuesRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        void Record(string type, string connection, string queue, string jobName)
        {
            var opts = pulse.Options.Recorders.Queues;
            if (_disposed || !opts.Enabled || !pulse.IsRecording || !RecorderHelpers.ShouldSample(opts.SampleRate))
                return;
            if (RecorderHelpers.ShouldIgnore(jobName, opts.Ignore))
                return;
            pulse.Record(type, $"{connection}:{queue}", aggregates: PulseAggregate.Count, onlyBuckets: true);
        }

        _subscriptions.Add(events.Subscribe<JobQueued>(e => Record("queued", e.ConnectionName, e.Queue, e.Job.GetType().Name)));
        _subscriptions.Add(events.Subscribe<JobProcessing>(e => Record("processing", e.ConnectionName, e.Job.Queue, e.Job.ResolveName())));
        _subscriptions.Add(events.Subscribe<JobProcessed>(e => Record("processed", e.ConnectionName, e.Job.Queue, e.Job.ResolveName())));
        _subscriptions.Add(events.Subscribe<JobReleasedAfterException>(e => Record("released", e.ConnectionName, e.Job.Queue, e.Job.ResolveName())));
        _subscriptions.Add(events.Subscribe<JobFailed>(e => Record("failed", e.ConnectionName, e.Job.Queue, e.Job.ResolveName())));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}

/// <summary>Recorder #8: <c>CacheInteractions</c> — records <c>cache_hit</c> and <c>cache_miss</c> with ignore/groups.</summary>
public sealed class CacheInteractionsRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.Subscribe<CacheHit>(e => Record(pulse, "cache_hit", e.Key)));
        _subscriptions.Add(events.Subscribe<CacheMissed>(e => Record(pulse, "cache_miss", e.Key)));
    }

    private void Record(Pulse pulse, string type, string rawKey)
    {
        var opts = pulse.Options.Recorders.CacheInteractions;
        if (_disposed || !opts.Enabled || !pulse.IsRecording || !RecorderHelpers.ShouldSample(opts.SampleRate))
            return;
        if (RecorderHelpers.ShouldIgnore(rawKey, opts.Ignore))
            return;

        var grouped = RecorderHelpers.ApplyGroups(rawKey, opts.Groups);
        pulse.Record(type, grouped, aggregates: PulseAggregate.Count);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}
