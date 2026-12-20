using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

public sealed class LaraNetMetricsM8Tests
{
    [Fact]
    public async Task HttpKernelRecordsDurationAndErrorsWhenListenerIsAttached()
    {
        var durations = new ConcurrentBag<(double Value, string Route, int Status)>();
        var errors = new ConcurrentBag<(long Value, string Route, int Status)>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LaraNetMetrics.MeterName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((inst, value, tags, _) =>
        {
            if (inst.Name != "laranet.http.request.duration") return;
            var route = "";
            var status = 0;
            foreach (var tag in tags)
            {
                if (tag.Key == "http.route") route = tag.Value?.ToString() ?? "";
                else if (tag.Key == "http.response.status_code" && tag.Value is int s) status = s;
            }
            durations.Add((value, route, status));
        });
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
        {
            if (inst.Name != "laranet.http.request.errors") return;
            var route = "";
            var status = 0;
            foreach (var tag in tags)
            {
                if (tag.Key == "http.route") route = tag.Value?.ToString() ?? "";
                else if (tag.Key == "http.response.status_code" && tag.Value is int s) status = s;
            }
            errors.Add((value, route, status));
        });
        listener.Start();

        var app = Application.Configure()
            .WithRoutes(routes => routes.Map(r =>
            {
                r.Get("/m8-metric-ok/{id}", (_, _) => ValueTask.FromResult(Response.Text("ok")));
                r.Get("/m8-metric-boom", (_, _) => throw new InvalidOperationException("boom"));
            }))
            .Build();

        var okReq = Request.Create("GET", "/m8-metric-ok/42");
        var okResp = await app.Kernel.HandleAsync(okReq, CancellationToken.None);
        Assert.Equal(200, okResp.StatusCode);

        var errReq = Request.Create("GET", "/m8-metric-boom");
        var errResp = await app.Kernel.HandleAsync(errReq, CancellationToken.None);
        Assert.Equal(500, errResp.StatusCode);

        Assert.Contains(durations, d => d.Route == "/m8-metric-ok/{id}" && d.Status == 200 && d.Value >= 0);
        Assert.Contains(durations, d => d.Route == "/m8-metric-boom" && d.Status == 500 && d.Value >= 0);
        Assert.Contains(errors, e => e.Route == "/m8-metric-boom" && e.Status == 500 && e.Value == 1);
    }

    [Fact]
    public async Task QueueWorkerRecordsJobDurationRetriesAndFailures()
    {
        var outcomes = new ConcurrentBag<string>();
        long retries = 0;
        long failures = 0;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LaraNetMetrics.MeterName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((inst, _, tags, _) =>
        {
            if (inst.Name != "laranet.queue.job.duration") return;
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome" && tag.Value is string o)
                    outcomes.Add(o);
            }
        });
        listener.SetMeasurementEventCallback<long>((inst, value, _, _) =>
        {
            if (inst.Name == "laranet.queue.job.retries") Interlocked.Add(ref retries, value);
            else if (inst.Name == "laranet.queue.job.failures") Interlocked.Add(ref failures, value);
        });
        listener.Start();

        var services = new ServiceCollection();
        services.AddQueue(_ => { });
        await using var sp = services.BuildServiceProvider();

        var worker = new QueueWorker(sp);
        var opts = new WorkerOptions { MaxTries = 2, Backoff = "0" };

        // Attempt 1 throws -> retried; attempt 2 throws -> failed (MaxTries = 2).
        var attempt1 = new StubFailingQueuedJob(sp, attempts: 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ProcessAsync("stub", attempt1, opts));

        var attempt2 = new StubFailingQueuedJob(sp, attempts: 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ProcessAsync("stub", attempt2, opts));

        Assert.Contains("retried", outcomes);
        Assert.Contains("failed", outcomes);
        Assert.True(Interlocked.Read(ref retries) >= 1);
        Assert.True(Interlocked.Read(ref failures) >= 1);
    }

    [Fact]
    public void NotificationDeliveryDelayRecordsNonNegativeValue()
    {
        var recorded = new ConcurrentBag<(double Delay, string Channel)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LaraNetMetrics.MeterName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((inst, value, tags, _) =>
        {
            if (inst.Name != "laranet.notification.delivery_delay") return;
            var channel = "";
            foreach (var tag in tags)
            {
                if (tag.Key == "channel") channel = tag.Value?.ToString() ?? "";
            }
            recorded.Add((value, channel));
        });
        listener.Start();

        LaraNetMetrics.RecordNotificationDeliveryDelay("mail", 42.5);
        LaraNetMetrics.RecordNotificationDeliveryDelay("mail", -5);

        Assert.Contains(recorded, r => r.Channel == "mail" && Math.Abs(r.Delay - 42.5) < 0.001);
        Assert.Contains(recorded, r => r.Channel == "mail" && Math.Abs(r.Delay) < 0.001);
    }

    private sealed class StubFailingQueuedJob(IServiceProvider sp, int attempts)
        : QueuedJob(sp, "stub", "default")
    {
        public override string JobId => $"job-{attempts}";
        public override string RawBody => """{"uuid":"00000000-0000-0000-0000-000000000001","displayName":"FlakyJob","job":"Stub@call","data":{}}""";
        public override int Attempts => attempts;

        public override ValueTask FireAsync()
            => ValueTask.FromException(new InvalidOperationException("simulated failure"));

        protected override ValueTask<bool> DeleteReservedAsync()
            => ValueTask.FromResult(true);

        protected override ValueTask<bool> ReleaseReservedAsync(int delaySeconds, bool countAttempt)
            => ValueTask.FromResult(true);
    }
}
