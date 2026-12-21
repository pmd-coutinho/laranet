using System.Collections.Concurrent;
using System.Diagnostics;
using LaraNet.Core.Auth;
using LaraNet.Core.Auth.Events;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Http.Client.Events;
using LaraNet.Core.Queue.Events;

namespace LaraNet.Pulse.Recorders;

/// <summary>Recorder #2: <c>SlowRequests</c> — records <c>slow_request</c> and <c>slow_user_request</c>.</summary>
public sealed class SlowRequestsRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.Subscribe<RequestHandled>(e =>
        {
            var opts = pulse.Options.Recorders.SlowRequests;
            if (_disposed || !opts.Enabled || !pulse.IsRecording)
                return;

            var ms = (long)Math.Round(e.Duration.TotalMilliseconds);
            if (RecorderHelpers.IsDefinitelyFast(ms, opts.ThresholdMs, opts.Thresholds))
                return;

            if (!RecorderHelpers.ShouldSample(opts.SampleRate))
                return;

            var uri = pulse.Scrubber.ScrubUrl(e.Request.Path, stripQueryString: true);
            if (RecorderHelpers.ShouldIgnore(uri, opts.Ignore))
                return;

            if (opts.Thresholds.Count > 0)
            {
                var threshold = RecorderHelpers.ResolveThreshold(uri, opts.ThresholdMs, opts.Thresholds);
                if (ms < threshold)
                    return;
            }

            var action = e.ControllerAction ?? e.RouteTemplate ?? uri;
            var key = RecorderHelpers.FormatJsonArrayKey(RecorderHelpers.ToUpperMethod(e.Request.Method), uri, action);
            pulse.Record("slow_request", key, ms, aggregates: PulseAggregate.Max | PulseAggregate.Count);

            var userId = pulse.ExtractUserId(e.Request.GetUser<object>()) ?? Pulse.RememberedUserId;
            if (!string.IsNullOrEmpty(userId))
                pulse.Record("slow_user_request", userId, aggregates: PulseAggregate.Count);
        }));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}

/// <summary>Recorder #5: <c>SlowOutgoingRequests</c> — records <c>slow_outgoing_request</c> from HTTP client events.</summary>
public sealed class SlowOutgoingRequestsRecorder : IPulseRecorder
{
    private readonly ConcurrentDictionary<ClientRequest, long> _starts = new();
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.Subscribe<RequestSending>(e =>
        {
            if (!_disposed && pulse.Options.Recorders.SlowOutgoingRequests.Enabled && pulse.IsRecording)
                _starts[e.Request] = Stopwatch.GetTimestamp();
        }));

        _subscriptions.Add(events.Subscribe<ResponseReceived>(e => Record(pulse, e.Request)));
        _subscriptions.Add(events.Subscribe<ConnectionFailed>(e => Record(pulse, e.Request)));
    }

    private void Record(Pulse pulse, ClientRequest request)
    {
        if (_disposed || !_starts.TryRemove(request, out var started))
            return;

        var opts = pulse.Options.Recorders.SlowOutgoingRequests;
        if (!opts.Enabled || !pulse.IsRecording)
            return;

        var ms = (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        if (RecorderHelpers.IsDefinitelyFast(ms, opts.ThresholdMs, opts.Thresholds))
            return;

        if (!RecorderHelpers.ShouldSample(opts.SampleRate))
            return;

        var rawUri = request.Url ?? string.Empty;
        var cleaned = pulse.Scrubber.ScrubUrl(rawUri, stripQueryString: true);
        if (RecorderHelpers.ShouldIgnore(cleaned, opts.Ignore))
            return;

        if (opts.Thresholds.Count > 0)
        {
            var threshold = RecorderHelpers.ResolveThreshold(cleaned, opts.ThresholdMs, opts.Thresholds);
            if (ms < threshold)
                return;
        }

        var grouped = RecorderHelpers.ApplyGroups(cleaned, opts.Groups);
        var key = RecorderHelpers.FormatJsonArrayKey(RecorderHelpers.ToUpperMethod(request.Method), grouped);
        pulse.Record("slow_outgoing_request", key, ms, aggregates: PulseAggregate.Max | PulseAggregate.Count);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
        _starts.Clear();
    }
}

/// <summary>Recorder #9: <c>UserRequests</c> — records <c>user_request</c> (including automatic <c>Logout</c> attribution).</summary>
public sealed class UserRequestsRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(events.Subscribe<Logout>(e =>
        {
            if (!_disposed && e.User is not null)
                pulse.RememberUser(e.User);
        }));

        _subscriptions.Add(events.Subscribe<RequestHandled>(e =>
        {
            var opts = pulse.Options.Recorders.UserRequests;
            try
            {
                if (_disposed || !opts.Enabled || !pulse.IsRecording)
                    return;

                var userId = pulse.ExtractUserId(e.Request.GetUser<object>()) ?? Pulse.RememberedUserId;
                if (string.IsNullOrEmpty(userId))
                    return;

                if (!RecorderHelpers.ShouldSample(opts.SampleRate))
                    return;

                var uri = pulse.Scrubber.ScrubUrl(e.Request.Path, stripQueryString: true);
                if (RecorderHelpers.ShouldIgnore(uri, opts.Ignore))
                    return;

                pulse.Record("user_request", userId, aggregates: PulseAggregate.Count);
            }
            finally
            {
                Pulse.ClearRememberedUser();
            }
        }));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}

/// <summary>Recorder #10: <c>UserJobs</c> — records <c>user_job</c> automatically when a job is dispatched by an authenticated user.</summary>
public sealed class UserJobsRecorder : IPulseRecorder
{
    private readonly List<IDisposable> _subscriptions = [];
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscriptions.Add(RequestContext.Enable());
        _subscriptions.Add(events.Subscribe<JobQueued>(e =>
        {
            var opts = pulse.Options.Recorders.UserJobs;
            if (_disposed || !opts.Enabled || !pulse.IsRecording || !RecorderHelpers.ShouldSample(opts.SampleRate))
                return;

            var jobName = e.Job.GetType().FullName ?? e.Job.GetType().Name;
            if (RecorderHelpers.ShouldIgnore(jobName, opts.Ignore))
                return;

            var reqUser = (RequestContext.Current ?? Pulse.CurrentRequest)?.GetUser<object>();
            var userId = pulse.ExtractUserId(reqUser) ?? Pulse.RememberedUserId;
            if (!string.IsNullOrEmpty(userId))
                pulse.Record("user_job", userId, aggregates: PulseAggregate.Count);
        }));
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}
