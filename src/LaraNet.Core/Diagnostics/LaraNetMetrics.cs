using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LaraNet.Core.Diagnostics;

/// <summary>
/// Process-wide <see cref="System.Diagnostics.Metrics.Meter"/> for LaraNet HTTP, queue, and notification telemetry.
/// All recording helpers short-circuit on <see cref="Instrument.Enabled"/> so applications without a listener pay no
/// measurement or tag allocation cost.
/// </summary>
public static class LaraNetMetrics
{
    public const string MeterName = "LaraNet";

    public static readonly Meter Meter = new(MeterName);

    public static readonly Histogram<double> HttpRequestDuration = Meter.CreateHistogram<double>(
        "laranet.http.request.duration",
        unit: "ms",
        description: "HTTP request duration in milliseconds.");

    public static readonly Counter<long> HttpRequestErrors = Meter.CreateCounter<long>(
        "laranet.http.request.errors",
        unit: "{error}",
        description: "HTTP 5xx responses and unhandled request exceptions.");

    public static readonly Histogram<double> QueueJobDuration = Meter.CreateHistogram<double>(
        "laranet.queue.job.duration",
        unit: "ms",
        description: "Queued job execution duration in milliseconds.");

    public static readonly Counter<long> QueueJobRetries = Meter.CreateCounter<long>(
        "laranet.queue.job.retries",
        unit: "{retry}",
        description: "Queued job retries after exception.");

    public static readonly Counter<long> QueueJobFailures = Meter.CreateCounter<long>(
        "laranet.queue.job.failures",
        unit: "{failure}",
        description: "Queued jobs that failed permanently.");

    public static readonly Histogram<double> NotificationDeliveryDelay = Meter.CreateHistogram<double>(
        "laranet.notification.delivery_delay",
        unit: "ms",
        description: "Delay from notification creation to delivery completion in milliseconds.");

    public static void RecordHttpRequest(string method, string route, int statusCode, double durationMs)
    {
        if (HttpRequestDuration.Enabled)
        {
            HttpRequestDuration.Record(
                durationMs,
                new KeyValuePair<string, object?>("http.request.method", method),
                new KeyValuePair<string, object?>("http.route", route),
                new KeyValuePair<string, object?>("http.response.status_code", statusCode));
        }

        if (statusCode >= 500 && HttpRequestErrors.Enabled)
        {
            HttpRequestErrors.Add(
                1,
                new KeyValuePair<string, object?>("http.request.method", method),
                new KeyValuePair<string, object?>("http.route", route),
                new KeyValuePair<string, object?>("http.response.status_code", statusCode));
        }
    }

    public static void RecordQueueJob(string queue, string outcome, double durationMs)
    {
        if (!QueueJobDuration.Enabled)
            return;

        QueueJobDuration.Record(
            durationMs,
            new KeyValuePair<string, object?>("queue", queue),
            new KeyValuePair<string, object?>("outcome", outcome));
    }

    public static void RecordQueueRetry(string queue)
    {
        if (!QueueJobRetries.Enabled)
            return;

        QueueJobRetries.Add(1, new KeyValuePair<string, object?>("queue", queue));
    }

    public static void RecordQueueFailure(string queue)
    {
        if (!QueueJobFailures.Enabled)
            return;

        QueueJobFailures.Add(1, new KeyValuePair<string, object?>("queue", queue));
    }

    public static void RecordNotificationDeliveryDelay(string channel, double delayMs)
    {
        if (!NotificationDeliveryDelay.Enabled)
            return;

        NotificationDeliveryDelay.Record(
            Math.Max(0, delayMs),
            new KeyValuePair<string, object?>("channel", channel));
    }
}
