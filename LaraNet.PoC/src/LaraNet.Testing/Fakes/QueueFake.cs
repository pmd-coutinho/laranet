using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Core.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Queue</c> facade's fakes: <c>Queue::fake()</c>, <c>Queue::fakeExcept()</c>, <c>Queue::fakeFor()</c> and
/// <c>Queue::fakeExceptFor()</c>. Each fakes one application's queue connections; dispose the returned
/// <see cref="QueueFake"/>, or the <see cref="TestApplication"/> it was made from, to restore them.
/// </summary>
/// <remarks>Inside a namespace that ends in <c>.Queue</c>, alias it: <c>using Queue = LaraNet.Testing.Fakes.Queue;</c>.</remarks>
public static class Queue
{
    /// <summary>
    /// <c>Queue::fake($jobsToFake)</c>: jobs pushed onto any connection are recorded instead of queued. With
    /// <paramref name="jobsToFake"/>, only those jobs (<c>instanceof</c> the class, or passing a predicate) are faked,
    /// and the others go to their real connection.
    /// </summary>
    public static QueueFake Fake(TestApplication app, params FakeFilter[] jobsToFake)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => Fake(app.Services, jobsToFake));

    /// <inheritdoc cref="Fake(TestApplication, FakeFilter[])"/>
    public static QueueFake Fake(IServiceProvider services, params FakeFilter[] jobsToFake)
        => new(Manager(services), jobsToFake, []);

    /// <summary><c>Queue::fakeExcept($jobsToAllow)</c>: every job but these is faked.</summary>
    public static QueueFake FakeExcept(TestApplication app, params FakeFilter[] jobsToAllow)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => FakeExcept(app.Services, jobsToAllow));

    /// <inheritdoc cref="FakeExcept(TestApplication, FakeFilter[])"/>
    public static QueueFake FakeExcept(IServiceProvider services, params FakeFilter[] jobsToAllow)
        => new(Manager(services), [], jobsToAllow);

    /// <summary>
    /// <c>Queue::fakeFor($callable, $jobsToFake)</c>: fakes the queue while <paramref name="callback"/> runs, then
    /// restores it, and returns the callback's result.
    /// </summary>
    public static Task<T> FakeFor<T>(TestApplication app, Func<QueueFake, Task<T>> callback, params FakeFilter[] jobsToFake)
        => FakeFor((app ?? throw new ArgumentNullException(nameof(app))).Services, callback, jobsToFake);

    /// <inheritdoc cref="FakeFor{T}(TestApplication, Func{QueueFake, Task{T}}, FakeFilter[])"/>
    public static async Task<T> FakeFor<T>(IServiceProvider services, Func<QueueFake, Task<T>> callback, params FakeFilter[] jobsToFake)
    {
        ArgumentNullException.ThrowIfNull(callback);
        using var fake = Fake(services, jobsToFake);
        return await callback(fake).ConfigureAwait(false);
    }

    /// <summary><c>Queue::fakeExceptFor($callable, $jobsToAllow)</c>: fakes every job but these while <paramref name="callback"/> runs.</summary>
    public static Task<T> FakeExceptFor<T>(TestApplication app, Func<QueueFake, Task<T>> callback, params FakeFilter[] jobsToAllow)
        => FakeExceptFor((app ?? throw new ArgumentNullException(nameof(app))).Services, callback, jobsToAllow);

    /// <inheritdoc cref="FakeExceptFor{T}(TestApplication, Func{QueueFake, Task{T}}, FakeFilter[])"/>
    public static async Task<T> FakeExceptFor<T>(IServiceProvider services, Func<QueueFake, Task<T>> callback, params FakeFilter[] jobsToAllow)
    {
        ArgumentNullException.ThrowIfNull(callback);
        using var fake = FakeExcept(services, jobsToAllow);
        return await callback(fake).ConfigureAwait(false);
    }

    internal static QueueManager Manager(IServiceProvider services)
        => (services ?? throw new ArgumentNullException(nameof(services))).GetService<QueueManager>()
           ?? throw new InvalidOperationException("The queue and bus fakes need the application's queue: call services.AddQueue(...).");
}

/// <summary>One job the queue fake recorded: the job, the queue it was pushed onto (null for the default), and the data.</summary>
public sealed record PushedJob(Job Job, string? Queue, string Data);

/// <summary>
/// One raw payload the queue fake recorded (Laravel's <c>rawPushes</c> entry): the payload, the queue, and the delay
/// LaraNet's <c>PushRawAsync</c> takes where Laravel's takes <c>$options</c>.
/// </summary>
public sealed record RawPush(string Payload, string? Queue, TimeSpan? Delay);

/// <summary>
/// Laravel's <c>QueueFake</c>: stands in for every connection of one application, records the jobs pushed, delayed or
/// pushed in bulk, and asserts on them with Laravel's failure messages. A job is keyed by its exact class; the queue
/// recorded is the one the job was pushed onto (null when it named none), as Laravel records <c>$queue</c>. Disposing
/// it restores the application's connections.
/// </summary>
public sealed class QueueFake : IQueueFakeSeam, IDisposable, IOwnedFake
{
    TestApplication? IOwnedFake.Owner { get; set; }

    bool IOwnedFake.IsLive => !_disposed;

    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;

    string IOwnedFake.Facade => "Queue";

    private readonly QueueManager _manager;
    private readonly IQueueFakeSeam? _previous;
    private readonly List<FakeFilter> _jobsToFake;
    private readonly List<FakeFilter> _jobsToBeQueued;
    private readonly Lock _gate = new();
    private readonly List<Type> _order = [];
    private readonly Dictionary<Type, List<PushedJob>> _jobs = [];
    private readonly List<RawPush> _rawPushes = [];
    private bool _disposed;

    internal QueueFake(QueueManager manager, IEnumerable<FakeFilter> jobsToFake, IEnumerable<FakeFilter> jobsToBeQueued)
    {
        _manager = manager;
        _jobsToFake = [.. jobsToFake];
        _jobsToBeQueued = [.. jobsToBeQueued];
        Seams.SwitchOn("Queue.Fake");
        // Read and install under the fakes' gate, so TestApplication.Track's check sees every fake installed before it.
        lock (FakeSlots.Gate)
        {
            _previous = manager.QueueFake;
            manager.QueueFake = this;
        }
    }

    /// <summary><c>Queue::fake()-&gt;except($jobsToBeQueued)</c>: these jobs go to their real connection.</summary>
    public QueueFake Except(params FakeFilter[] jobsToBeQueued)
    {
        lock (_gate)
            _jobsToBeQueued.AddRange(jobsToBeQueued);
        return this;
    }

    // ------------------------------------------------------------------ assertions

    /// <summary><c>assertPushed($job, $callback)</c>: a <typeparamref name="TJob"/> was pushed (and passed the callback).</summary>
    public void AssertPushed<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => AssertPushed<TJob>(callback is null ? null : (job, _) => callback(job));

    /// <summary><c>assertPushed($job, fn ($job, $queue) =&gt; ...)</c>: the callback also gets the queue.</summary>
    public void AssertPushed<TJob>(Func<TJob, string?, bool>? callback) where TJob : Job
        => Check.That(Pushed(callback).Count > 0, $"The expected [{FakeNames.Of(typeof(TJob))}] job was not pushed.");

    /// <summary><c>assertPushed($job, $times)</c>: the same as <see cref="AssertPushedTimes{TJob}"/>.</summary>
    public void AssertPushed<TJob>(int times) where TJob : Job => AssertPushedTimes<TJob>(times);

    /// <summary><c>assertPushedTimes($job, $times)</c>.</summary>
    public void AssertPushedTimes<TJob>(int times = 1) where TJob : Job
    {
        var count = Pushed<TJob>().Count;
        Check.That(count == times, $"The expected [{FakeNames.Of(typeof(TJob))}] job was pushed {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    /// <summary><c>assertPushedOn($queue, $job, $callback)</c>: pushed onto <paramref name="queue"/>.</summary>
    public void AssertPushedOn<TJob>(string? queue, Func<TJob, bool>? callback = null) where TJob : Job
        => AssertPushed<TJob>((job, pushedQueue) => pushedQueue == queue && (callback is null || callback(job)));

    /// <summary>
    /// <c>assertPushedWithChain($job, $expectedChain, $callback)</c>: a <typeparamref name="TJob"/> was pushed with this
    /// chain. The chain is classes (<see cref="Type"/>s, compared in order), or job instances (compared by their
    /// serialized form, as Laravel compares <c>serialize($job)</c>).
    /// </summary>
    public void AssertPushedWithChain<TJob>(IEnumerable<object> expectedChain, Func<TJob, bool>? callback = null) where TJob : Job
    {
        ArgumentNullException.ThrowIfNull(expectedChain);
        var expected = expectedChain.ToList();
        var pushed = Pushed(callback);
        Check.That(pushed.Count > 0, $"The expected [{FakeNames.Of(typeof(TJob))}] job was not pushed.");
        Check.That(expected.Count > 0, "The expected chain can not be empty.");
        Check.That(pushed.Any(job => Chains.Matches(job, expected)), "The expected chain was not pushed.");
    }

    /// <summary><c>assertPushedWithoutChain($job, $callback)</c>: a <typeparamref name="TJob"/> was pushed with no chain.</summary>
    public void AssertPushedWithoutChain<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
    {
        var pushed = Pushed(callback);
        Check.That(pushed.Count > 0, $"The expected [{FakeNames.Of(typeof(TJob))}] job was not pushed.");
        Check.That(pushed.Any(job => Chains.Matches(job, [])), "The expected chain was not pushed.");
    }

    /// <summary><c>assertNotPushed($job, $callback)</c>.</summary>
    public void AssertNotPushed<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(Pushed(callback).Count == 0, $"The unexpected [{FakeNames.Of(typeof(TJob))}] job was pushed.");

    /// <summary><c>assertCount($expectedCount)</c>: how many jobs were pushed, of every class.</summary>
    public void AssertCount(int expectedCount)
    {
        int actual;
        lock (_gate)
            actual = _jobs.Values.Sum(static list => list.Count);
        Check.That(actual == expectedCount, $"Expected {expectedCount} jobs to be pushed, but found {actual} instead.");
    }

    /// <summary><c>assertNothingPushed()</c>: lists the classes pushed.</summary>
    public void AssertNothingPushed()
    {
        string names;
        bool empty;
        lock (_gate)
        {
            empty = _order.Count == 0;
            names = string.Join("\n- ", _order.Select(FakeNames.Of));
        }
        Check.That(empty, $"The following jobs were pushed unexpectedly:\n\n- {names}\n");
    }

    // ------------------------------------------------------------------ inspection

    /// <summary><c>pushed($job, $callback)</c>: the recorded <typeparamref name="TJob"/> jobs that pass the callback.</summary>
    public IReadOnlyList<TJob> Pushed<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Pushed<TJob>(callback is null ? null : (job, _) => callback(job));

    /// <summary><c>pushed($job, fn ($job, $queue) =&gt; ...)</c>.</summary>
    public IReadOnlyList<TJob> Pushed<TJob>(Func<TJob, string?, bool>? callback) where TJob : Job
    {
        callback ??= static (_, _) => true;
        List<PushedJob> list;
        lock (_gate)
            list = _jobs.TryGetValue(typeof(TJob), out var found) ? [.. found] : [];
        return [.. list.Where(p => callback((TJob)p.Job, p.Queue)).Select(static p => (TJob)p.Job)];
    }

    /// <summary><c>hasPushed($job)</c>.</summary>
    public bool HasPushed<TJob>() where TJob : Job
    {
        lock (_gate)
            return _jobs.ContainsKey(typeof(TJob));
    }

    /// <summary><c>pushedJobs()</c>: every recorded job, by class, in the order first pushed.</summary>
    public IReadOnlyDictionary<Type, IReadOnlyList<PushedJob>> PushedJobs()
    {
        lock (_gate)
            return _order.ToDictionary(static t => t, t => (IReadOnlyList<PushedJob>)[.. _jobs[t]]);
    }

    /// <summary>
    /// <c>pushedRaw($callback)</c>: the raw payloads pushed (Laravel's <c>pushRaw</c> records them and never sends
    /// them), that pass the callback, which gets the payload and the queue.
    /// </summary>
    public IReadOnlyList<RawPush> PushedRaw(Func<string, string?, bool>? callback = null)
    {
        callback ??= static (_, _) => true;
        return [.. RawPushes().Where(p => callback(p.Payload, p.Queue))];
    }

    /// <summary><c>rawPushes()</c>: every raw payload pushed, in order.</summary>
    public IReadOnlyList<RawPush> RawPushes()
    {
        lock (_gate)
            return [.. _rawPushes];
    }

    /// <summary>
    /// <c>listenersPushed($listenerClass, $callback)</c>: the queued-listener jobs pushed for
    /// <typeparamref name="TListener"/>, that pass the callback, which gets the event, the job and the queue.
    /// </summary>
    public IReadOnlyList<CallQueuedListener> ListenersPushed<TListener>(Func<object, CallQueuedListener, string?, bool>? callback = null)
    {
        var name = QueueRegistry.Find(typeof(TListener))?.Name ?? FakeNames.Of(typeof(TListener));
        callback ??= static (_, _, _) => true;
        List<PushedJob> list;
        lock (_gate)
            list = _jobs.TryGetValue(typeof(CallQueuedListener), out var found) ? [.. found] : [];
        return [.. list.Select(static p => (Job: (CallQueuedListener)p.Job, p.Queue))
            .Where(p => p.Job.ListenerClass == name && callback(p.Job.Event, p.Job, p.Queue))
            .Select(static p => p.Job)];
    }

    /// <summary><c>size($queue)</c>: how many recorded jobs were pushed onto <paramref name="queue"/> (null: onto no named queue).</summary>
    public long Size(string? queue = null)
    {
        lock (_gate)
            return _jobs.Values.SelectMany(static l => l).Count(p => p.Queue == queue);
    }

    /// <summary>Restores the application's connections.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (FakeSlots.Gate)
        {
            if (ReferenceEquals(_manager.QueueFake, this))
                _manager.QueueFake = LivePrevious();
        }
    }

    // The fake below this one that is still live: a fake disposed out of order is skipped, never reinstalled.
    private IQueueFakeSeam? LivePrevious()
    {
        var previous = _previous;
        while (previous is QueueFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }

    // ------------------------------------------------------------------ the seam

    IQueue IQueueFakeSeam.Connection(string name, QueueManager queues) => new FakeConnection(this, name, queues);

    // Laravel's shouldFakeJob: never a job in except() (instanceof or closure); every job without a list; else one on it.
    private bool ShouldFake(Job job)
    {
        lock (_gate)
        {
            if (_jobsToBeQueued.Any(f => f.MatchesInstance(job)))
                return false;
            return _jobsToFake.Count == 0 || _jobsToFake.Any(f => f.MatchesInstance(job));
        }
    }

    private void RecordRaw(RawPush push)
    {
        lock (_gate)
            _rawPushes.Add(push);
    }

    private void Record(Job job, string? queue)
    {
        lock (_gate)
        {
            var type = job.GetType();
            if (!_jobs.TryGetValue(type, out var list))
            {
                _jobs[type] = list = [];
                _order.Add(type);
            }
            list.Add(new PushedJob(job, queue, string.Empty));
        }
    }

    /// <summary>
    /// A connection under the fake (Laravel's <c>QueueFake::connection()</c> returns the fake itself): faked jobs are
    /// recorded, the others go to the real connection. Popping, clearing and the pending, delayed and reserved sizes
    /// are the real connection's.
    /// </summary>
    private sealed class FakeConnection(QueueFake fake, string name, QueueManager queues) : IQueue
    {
        private readonly string _name = name;

        private IQueue Real => queues.RealConnection(_name);

        public string ConnectionName { get; set; } = name;

        public string DefaultQueue => Real.DefaultQueue;

        // Laravel's QueueFake::size counts the recorded jobs on that queue.
        public ValueTask<long> SizeAsync(string? queue = null, CancellationToken ct = default) => ValueTask.FromResult(fake.Size(queue));

        public ValueTask<long> PendingSizeAsync(string? queue = null, CancellationToken ct = default) => Real.PendingSizeAsync(queue, ct);

        public ValueTask<long> DelayedSizeAsync(string? queue = null, CancellationToken ct = default) => Real.DelayedSizeAsync(queue, ct);

        public ValueTask<long> ReservedSizeAsync(string? queue = null, CancellationToken ct = default) => Real.ReservedSizeAsync(queue, ct);

        public ValueTask<long?> CreationTimeOfOldestPendingJobAsync(string? queue = null, CancellationToken ct = default)
            => Real.CreationTimeOfOldestPendingJobAsync(queue, ct);

        public ValueTask<string?> PushAsync(Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(job);
            if (!fake.ShouldFake(job))
                return Real.PushAsync(job, queue, context, ct);
            fake.Record(job, queue);
            return ValueTask.FromResult<string?>(null);
        }

        // Laravel's QueueFake::pushRaw records the payload (rawPushes) and sends nothing, whatever the filters.
        public ValueTask<string?> PushRawAsync(string payload, string? queue = null, TimeSpan? delay = null, EnqueueContext? context = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(payload);
            fake.RecordRaw(new RawPush(payload, queue, delay));
            return ValueTask.FromResult<string?>(null);
        }

        public ValueTask<string?> LaterAsync(TimeSpan delay, Job job, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(job);
            if (!fake.ShouldFake(job))
                return Real.LaterAsync(delay, job, queue, context, ct);
            fake.Record(job, queue);
            return ValueTask.FromResult<string?>(null);
        }

        // Laravel's QueueFake::bulk pushes each job.
        public async ValueTask BulkAsync(IEnumerable<Job> jobs, string? queue = null, EnqueueContext? context = null, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(jobs);
            foreach (var job in jobs)
                await PushAsync(job, queue, context, ct).ConfigureAwait(false);
        }

        public ValueTask<QueuedJob?> PopAsync(string? queue = null, CancellationToken ct = default) => Real.PopAsync(queue, ct);

        public ValueTask<long> ClearAsync(string? queue = null, CancellationToken ct = default) => Real.ClearAsync(queue, ct);
    }
}

/// <summary>Laravel's chain checks, shared by the queue and bus fakes.</summary>
internal static class Chains
{
    /// <summary>
    /// True when <paramref name="job"/>'s chain is <paramref name="expected"/>: by serialized form when every entry is a job
    /// (Laravel's <c>$job-&gt;chained == $chain</c> of <c>serialize()</c>d jobs), else by class: each entry is a
    /// <see cref="Type"/> or a job name, compared with <c>get_class(unserialize($job))</c>, and a job instance in such a
    /// list matches nothing, as in Laravel.
    /// </summary>
    public static bool Matches(Job job, IReadOnlyList<object> expected)
    {
        var chained = job.ChainedJobs ?? [];
        if (expected.Count > 0 && expected.All(static e => e is Job))
            return chained.SequenceEqual(expected.Select(static e => QueueRegistry.SerializeCommand(e)));
        return chained.Select(QueueRegistry.CommandNameOf).SequenceEqual(expected.Select(NameOf));
    }

    private static string NameOf(object entry) => entry switch
    {
        Type type => QueueRegistry.Find(type)?.Name ?? FakeNames.Of(type),
        string name => name,
        _ => "\0an object, which a chain of classes never holds",
    };
}
