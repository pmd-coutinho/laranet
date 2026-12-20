using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using LaraNet.Core.Diagnostics;
using Npgsql;

namespace Publishing.App.App.Services;

/// <summary>
/// Opt-in in-process telemetry collector for the M8 pilot. Attaches a <see cref="MeterListener"/> to
/// <see cref="LaraNetMetrics.MeterName"/> only when enabled (<c>LARANET_METRICS=1</c>), exposing a bounded
/// JSON snapshot (no personal data) on the loopback diagnostics listener.
/// </summary>
public sealed class PilotMetricsCollector : IDisposable
{
    private const int MaxSamplesPerBucket = 20_000;

    private readonly bool _enabled;
    private readonly MeterListener? _listener;
    private readonly ConcurrentDictionary<string, RouteBucket> _routes = new(StringComparer.Ordinal);
    private readonly SampleReservoir _deliveryDelay = new();
    private readonly SampleReservoir _queueDuration = new();
    private long _jobsProcessed;
    private long _jobsRetried;
    private long _jobsFailed;
    private long _jobsInterrupted;
    private long _queueRetriesTotal;
    private long _queueFailuresTotal;

    public PilotMetricsCollector(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
            return;

        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == LaraNetMetrics.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            },
        };
        _listener.SetMeasurementEventCallback<double>(OnDoubleMeasurement);
        _listener.SetMeasurementEventCallback<long>(OnLongMeasurement);
        _listener.Start();
    }

    public bool Enabled => _enabled;

    private void OnDoubleMeasurement(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        switch (instrument.Name)
        {
            case "laranet.http.request.duration":
            {
                var method = "UNKNOWN";
                var route = "unmatched";
                var status = 0;
                foreach (var tag in tags)
                {
                    if (tag.Key == "http.request.method" && tag.Value is string m) method = m;
                    else if (tag.Key == "http.route" && tag.Value is string r) route = r;
                    else if (tag.Key == "http.response.status_code" && tag.Value is int s) status = s;
                }
                var key = $"{method} {route}";
                var bucket = _routes.GetOrAdd(key, static _ => new RouteBucket());
                bucket.Record(value, status >= 500);
                break;
            }
            case "laranet.queue.job.duration":
            {
                _queueDuration.Add(value);
                foreach (var tag in tags)
                {
                    if (tag.Key != "outcome" || tag.Value is not string outcome) continue;
                    switch (outcome)
                    {
                        case "processed": Interlocked.Increment(ref _jobsProcessed); break;
                        case "retried": Interlocked.Increment(ref _jobsRetried); break;
                        case "failed": Interlocked.Increment(ref _jobsFailed); break;
                        case "interrupted": Interlocked.Increment(ref _jobsInterrupted); break;
                    }
                }
                break;
            }
            case "laranet.notification.delivery_delay":
                _deliveryDelay.Add(value);
                break;
        }
    }

    private void OnLongMeasurement(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
    {
        if (instrument.Name == "laranet.queue.job.retries")
            Interlocked.Add(ref _queueRetriesTotal, value);
        else if (instrument.Name == "laranet.queue.job.failures")
            Interlocked.Add(ref _queueFailuresTotal, value);
    }

    public async Task<string> RenderJsonSnapshotAsync(NpgsqlDataSource? dataSource, CancellationToken ct, bool reset = false)
    {
        var gcInfo = GC.GetGCMemoryInfo();
        long jobsPending = -1, jobsReserved = -1, failedJobs = -1;
        long notifPending = -1, notifProcessing = -1, notifDelivered = -1, notifFailed = -1;
        long pgActiveConns = -1, pgTotalConns = -1;

        if (dataSource is not null)
        {
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        SELECT
                          (SELECT count(*) FROM jobs WHERE reserved_at IS NULL),
                          (SELECT count(*) FROM jobs WHERE reserved_at IS NOT NULL),
                          (SELECT count(*) FROM failed_jobs),
                          (SELECT count(*) FROM post_notifications WHERE status = 'pending'),
                          (SELECT count(*) FROM post_notifications WHERE status = 'processing'),
                          (SELECT count(*) FROM post_notifications WHERE status = 'delivered'),
                          (SELECT count(*) FROM post_notifications WHERE status = 'failed'),
                          (SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND state = 'active'),
                          (SELECT count(*) FROM pg_stat_activity WHERE datname = current_database())
                        """;
                    await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        jobsPending = reader.GetInt64(0);
                        jobsReserved = reader.GetInt64(1);
                        failedJobs = reader.GetInt64(2);
                        notifPending = reader.GetInt64(3);
                        notifProcessing = reader.GetInt64(4);
                        notifDelivered = reader.GetInt64(5);
                        notifFailed = reader.GetInt64(6);
                        pgActiveConns = reader.GetInt64(7);
                        pgTotalConns = reader.GetInt64(8);
                    }
                }
            }
            catch
            {
                // Best-effort DB counters; leave -1 if DB is unreachable during an outage drill.
            }
        }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("timestamp_utc", DateTimeOffset.UtcNow.ToString("O"));
            w.WriteBoolean("enabled", _enabled);

            w.WriteStartObject("runtime");
            w.WriteNumber("heap_bytes", GC.GetTotalMemory(false));
            w.WriteNumber("heap_size_bytes", gcInfo.HeapSizeBytes);
            w.WriteNumber("gen0", GC.CollectionCount(0));
            w.WriteNumber("gen1", GC.CollectionCount(1));
            w.WriteNumber("gen2", GC.CollectionCount(2));
            w.WriteNumber("gc_pause_time_pct", Math.Round(gcInfo.PauseTimePercentage, 4));
            w.WriteNumber("gc_total_pause_ms", Math.Round(GC.GetTotalPauseDuration().TotalMilliseconds, 3));
            w.WriteNumber("threadpool_threads", ThreadPool.ThreadCount);
            w.WriteNumber("threadpool_pending", ThreadPool.PendingWorkItemCount);
            w.WriteEndObject();

            w.WriteStartObject("database");
            w.WriteNumber("pg_active_connections", pgActiveConns);
            w.WriteNumber("pg_total_connections", pgTotalConns);
            w.WriteNumber("jobs_pending", jobsPending);
            w.WriteNumber("jobs_reserved", jobsReserved);
            w.WriteNumber("failed_jobs", failedJobs);
            w.WriteNumber("notifications_pending", notifPending);
            w.WriteNumber("notifications_processing", notifProcessing);
            w.WriteNumber("notifications_delivered", notifDelivered);
            w.WriteNumber("notifications_failed", notifFailed);
            w.WriteEndObject();

            var queueStats = _queueDuration.ReadStats(reset);
            w.WriteStartObject("queue");
            w.WriteNumber("jobs_processed_total", Interlocked.Read(ref _jobsProcessed));
            w.WriteNumber("jobs_retried_total", Interlocked.Read(ref _jobsRetried));
            w.WriteNumber("jobs_failed_total", Interlocked.Read(ref _jobsFailed));
            w.WriteNumber("jobs_interrupted_total", Interlocked.Read(ref _jobsInterrupted));
            w.WriteNumber("retries_total", Interlocked.Read(ref _queueRetriesTotal));
            w.WriteNumber("failures_total", Interlocked.Read(ref _queueFailuresTotal));
            w.WriteNumber("interval_count", queueStats.Count);
            w.WriteNumber("interval_p50_ms", queueStats.P50);
            w.WriteNumber("interval_p99_ms", queueStats.P99);
            w.WriteNumber("interval_max_ms", queueStats.Max);
            w.WriteEndObject();

            var delayStats = _deliveryDelay.ReadStats(reset);
            w.WriteStartObject("delivery_delay");
            w.WriteNumber("interval_count", delayStats.Count);
            w.WriteNumber("interval_p50_ms", delayStats.P50);
            w.WriteNumber("interval_p95_ms", delayStats.P95);
            w.WriteNumber("interval_p99_ms", delayStats.P99);
            w.WriteNumber("interval_max_ms", delayStats.Max);
            w.WriteEndObject();

            w.WriteStartObject("routes");
            foreach (var (routeKey, bucket) in _routes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                var snap = bucket.ReadSnapshot(reset);
                w.WriteStartObject(routeKey);
                w.WriteNumber("total_requests", snap.TotalRequests);
                w.WriteNumber("total_errors_5xx", snap.TotalErrors);
                w.WriteNumber("interval_count", snap.Stats.Count);
                w.WriteNumber("interval_errors_5xx", snap.IntervalErrors);
                w.WriteNumber("interval_p50_ms", snap.Stats.P50);
                w.WriteNumber("interval_p95_ms", snap.Stats.P95);
                w.WriteNumber("interval_p99_ms", snap.Stats.P99);
                w.WriteNumber("interval_max_ms", snap.Stats.Max);
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose() => _listener?.Dispose();

    private sealed class RouteBucket
    {
        private readonly SampleReservoir _samples = new();
        private long _totalRequests;
        private long _totalErrors;
        private long _intervalErrors;

        public void Record(double ms, bool isError)
        {
            Interlocked.Increment(ref _totalRequests);
            if (isError)
            {
                Interlocked.Increment(ref _totalErrors);
                Interlocked.Increment(ref _intervalErrors);
            }
            _samples.Add(ms);
        }

        public (long TotalRequests, long TotalErrors, long IntervalErrors, PercentileStats Stats) ReadSnapshot(bool reset)
        {
            var intervalErrors = reset
                ? Interlocked.Exchange(ref _intervalErrors, 0)
                : Interlocked.Read(ref _intervalErrors);
            var stats = _samples.ReadStats(reset);
            return (Interlocked.Read(ref _totalRequests), Interlocked.Read(ref _totalErrors), intervalErrors, stats);
        }
    }

    private sealed class SampleReservoir
    {
        private readonly object _lock = new();
        private List<double> _values = new(256);

        public void Add(double value)
        {
            lock (_lock)
            {
                if (_values.Count < MaxSamplesPerBucket)
                    _values.Add(value);
            }
        }

        public PercentileStats ReadStats(bool reset)
        {
            List<double> snapshot;
            lock (_lock)
            {
                if (_values.Count == 0)
                    return default;
                if (reset)
                {
                    snapshot = _values;
                    _values = new List<double>(Math.Min(snapshot.Count, 1024));
                }
                else
                {
                    snapshot = [.. _values];
                }
            }
            snapshot.Sort();
            return new PercentileStats(
                snapshot.Count,
                Percentile(snapshot, 0.50),
                Percentile(snapshot, 0.95),
                Percentile(snapshot, 0.99),
                Math.Round(snapshot[^1], 3));
        }

        private static double Percentile(List<double> sorted, double p)
        {
            var idx = Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1);
            return Math.Round(sorted[idx], 3);
        }
    }

    private readonly record struct PercentileStats(int Count, double P50, double P95, double P99, double Max);
}
