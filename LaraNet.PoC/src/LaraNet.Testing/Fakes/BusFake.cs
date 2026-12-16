using LaraNet.Core.Queue;
using LaraNet.Core.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Bus</c> facade's fakes: <c>Bus::fake()</c> and <c>Bus::fakeExcept()</c>. Each fakes one application's
/// buses; dispose the returned <see cref="BusFake"/>, or the
/// <see cref="TestApplication"/> it was made from, to restore them.
/// </summary>
public static class Bus
{
    /// <summary>
    /// <c>Bus::fake($jobsToFake)</c>: jobs dispatched through the bus (<c>Dispatch</c>, <c>DispatchSync</c>,
    /// <c>DispatchNow</c>, <c>DispatchToQueue</c>, <c>DispatchAfterResponse</c>, chains) are recorded instead of run or
    /// queued, and every batch is recorded. With <paramref name="jobsToFake"/>, only those jobs (the exact class, or a
    /// predicate) are faked and the others are dispatched as usual. A unique job still takes its lock, as in Laravel.
    /// </summary>
    public static BusFake Fake(TestApplication app, params FakeFilter[] jobsToFake)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => Fake(app.Services, jobsToFake));

    /// <inheritdoc cref="Fake(TestApplication, FakeFilter[])"/>
    public static BusFake Fake(IServiceProvider services, params FakeFilter[] jobsToFake)
        => new(Queue.Manager(services), services, jobsToFake, []);

    /// <summary><c>Bus::fakeExcept($jobsToDispatch)</c>: every job but these is faked.</summary>
    public static BusFake FakeExcept(TestApplication app, params FakeFilter[] jobsToDispatch)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => FakeExcept(app.Services, jobsToDispatch));

    /// <inheritdoc cref="FakeExcept(TestApplication, FakeFilter[])"/>
    public static BusFake FakeExcept(IServiceProvider services, params FakeFilter[] jobsToDispatch)
        => new(Queue.Manager(services), services, [], jobsToDispatch);
}

/// <summary>
/// Laravel's <c>BusFake</c>: records the jobs and batches an application dispatches and asserts on them, with Laravel's
/// failure messages. A job is keyed by its exact class. It keeps Laravel's three lists: dispatched (<c>Dispatch</c>,
/// <c>DispatchNow</c>, <c>DispatchToQueue</c>), dispatched synchronously and dispatched after the response.
/// </summary>
/// <remarks>
/// A queued event listener and a queued broadcast are not bus dispatches in Laravel (they are pushed onto the queue
/// directly), so this fake lets them through; <see cref="QueueFake"/> records them.
/// </remarks>
public sealed class BusFake : IBusFakeSeam, IDisposable, IOwnedFake
{
    TestApplication? IOwnedFake.Owner { get; set; }

    bool IOwnedFake.IsLive => !_disposed;

    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;

    string IOwnedFake.Facade => "Bus";

    private readonly QueueManager _manager;
    private readonly IBusFakeSeam? _previous;
    private readonly List<FakeFilter> _jobsToFake;
    private readonly List<FakeFilter> _jobsToDispatch;
    private readonly Lock _gate = new();
    private readonly Recorder _commands = new();
    private readonly Recorder _sync = new();
    private readonly Recorder _afterResponse = new();
    private readonly List<PendingBatch> _batches = [];
    private readonly InMemoryBatchRepository _batchRepository;
    private readonly IServiceProvider _services;
    private bool _disposed;

    internal BusFake(QueueManager manager, IServiceProvider services, IEnumerable<FakeFilter> jobsToFake, IEnumerable<FakeFilter> jobsToDispatch)
    {
        _manager = manager;
        _services = services;
        _jobsToFake = [.. jobsToFake];
        _jobsToDispatch = [.. jobsToDispatch];
        _batchRepository = new InMemoryBatchRepository(services.GetService<TimeProvider>());
        Seams.SwitchOn("Bus.Fake");
        // Read and install under the fakes' gate, so TestApplication.Track's check sees every fake installed before it.
        lock (FakeSlots.Gate)
        {
            _previous = manager.BusFake;
            manager.BusFake = this;
        }
    }

    /// <summary><c>Bus::fake()-&gt;except($jobsToDispatch)</c>: these jobs are dispatched as usual.</summary>
    public BusFake Except(params FakeFilter[] jobsToDispatch)
    {
        lock (_gate)
            _jobsToDispatch.AddRange(jobsToDispatch);
        return this;
    }

    // ------------------------------------------------------------------ dispatched (all three lists)

    /// <summary>
    /// <c>assertDispatched($command, $callback)</c>: a <typeparamref name="TJob"/> was dispatched, synchronously or after
    /// the response (and passed the callback).
    /// </summary>
    public void AssertDispatched<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(Dispatched(callback).Count > 0 || DispatchedAfterResponse(callback).Count > 0 || DispatchedSync(callback).Count > 0,
            $"The expected [{Name<TJob>()}] job was not dispatched.");

    /// <summary><c>assertDispatched($command, $times)</c>: the same as <see cref="AssertDispatchedTimes{TJob}"/>.</summary>
    public void AssertDispatched<TJob>(int times) where TJob : Job => AssertDispatchedTimes<TJob>(times);

    /// <summary><c>assertDispatchedTimes($command, $times)</c>: counts all three lists.</summary>
    public void AssertDispatchedTimes<TJob>(int times = 1) where TJob : Job
    {
        var count = Dispatched<TJob>().Count + DispatchedAfterResponse<TJob>().Count + DispatchedSync<TJob>().Count;
        Check.That(count == times, $"The expected [{Name<TJob>()}] job was pushed {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    /// <summary><c>assertDispatchedOnce($command)</c>.</summary>
    public void AssertDispatchedOnce<TJob>() where TJob : Job => AssertDispatchedTimes<TJob>(1);

    /// <summary><c>assertNotDispatched($command, $callback)</c>: in none of the three lists.</summary>
    public void AssertNotDispatched<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(Dispatched(callback).Count == 0 && DispatchedAfterResponse(callback).Count == 0 && DispatchedSync(callback).Count == 0,
            $"The unexpected [{Name<TJob>()}] job was dispatched.");

    /// <summary>
    /// <c>assertNothingDispatched()</c>: nothing in the dispatched list. As in Laravel, jobs dispatched synchronously or
    /// after the response are not checked.
    /// </summary>
    public void AssertNothingDispatched()
    {
        var names = _commands.Names();
        Check.That(names.Count == 0, $"The following jobs were dispatched unexpectedly:\n\n- {string.Join("\n- ", names)}\n");
    }

    // ------------------------------------------------------------------ synchronously

    /// <summary><c>assertDispatchedSync($command, $callback)</c>.</summary>
    public void AssertDispatchedSync<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(DispatchedSync(callback).Count > 0, $"The expected [{Name<TJob>()}] job was not dispatched synchronously.");

    /// <summary><c>assertDispatchedSync($command, $times)</c>.</summary>
    public void AssertDispatchedSync<TJob>(int times) where TJob : Job => AssertDispatchedSyncTimes<TJob>(times);

    /// <summary><c>assertDispatchedSyncTimes($command, $times)</c>.</summary>
    public void AssertDispatchedSyncTimes<TJob>(int times = 1) where TJob : Job
    {
        var count = DispatchedSync<TJob>().Count;
        Check.That(count == times, $"The expected [{Name<TJob>()}] job was synchronously pushed {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    /// <summary><c>assertNotDispatchedSync($command, $callback)</c>.</summary>
    public void AssertNotDispatchedSync<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(DispatchedSync(callback).Count == 0, $"The unexpected [{Name<TJob>()}] job was dispatched synchronously.");

    // ------------------------------------------------------------------ after the response

    /// <summary><c>assertDispatchedAfterResponse($command, $callback)</c>.</summary>
    public void AssertDispatchedAfterResponse<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(DispatchedAfterResponse(callback).Count > 0, $"The expected [{Name<TJob>()}] job was not dispatched after sending the response.");

    /// <summary><c>assertDispatchedAfterResponse($command, $times)</c>.</summary>
    public void AssertDispatchedAfterResponse<TJob>(int times) where TJob : Job => AssertDispatchedAfterResponseTimes<TJob>(times);

    /// <summary><c>assertDispatchedAfterResponseTimes($command, $times)</c>.</summary>
    public void AssertDispatchedAfterResponseTimes<TJob>(int times = 1) where TJob : Job
    {
        var count = DispatchedAfterResponse<TJob>().Count;
        Check.That(count == times, $"The expected [{Name<TJob>()}] job was pushed {count} {FakeNames.Times(count)} instead of {times} {FakeNames.Times(times)}.");
    }

    /// <summary><c>assertNotDispatchedAfterResponse($command, $callback)</c>.</summary>
    public void AssertNotDispatchedAfterResponse<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
        => Check.That(DispatchedAfterResponse(callback).Count == 0, $"The unexpected [{Name<TJob>()}] job was dispatched after sending the response.");

    // ------------------------------------------------------------------ chains

    /// <summary>
    /// <c>assertChained($expectedChain)</c>: the first entry was dispatched with the rest as its chain. The first entry
    /// is a class (<see cref="Type"/>) or a job, which matches a dispatched job whose serialized form, without its chain,
    /// is the same. The rest are compared one by one, as Laravel's <c>assertDispatchedWithChainOfObjects</c> does: a
    /// <see cref="Type"/> (or a job name) by class, a job by its serialized form, and a <c>Func&lt;Job, bool&gt;</c>
    /// (Laravel's closure) called with the chained job. Only the dispatched list is searched for the chain, as in Laravel.
    /// </summary>
    public void AssertChained(params object[] expectedChain)
    {
        ArgumentNullException.ThrowIfNull(expectedChain);
        if (expectedChain.Length == 0)
            throw new ArgumentException("The chain needs its first job.", nameof(expectedChain));
        var first = expectedChain[0];
        Type type;
        Func<Job, bool>? callback = null;
        switch (first)
        {
            case Type t:
                type = t;
                break;
            case Job instance:
                type = instance.GetType();
                var serialized = QueueRegistry.SerializeCommand(instance);
                callback = job => SerializedWithoutChain(job) == serialized;
                break;
            default:
                throw new ArgumentException("The chain's first entry is a job class (a Type) or a job.", nameof(expectedChain));
        }
        // Laravel's assertDispatched($command, $callback) first, over all three lists.
        Check.That(_commands.Of(type, callback).Count > 0 || _afterResponse.Of(type, callback).Count > 0 || _sync.Of(type, callback).Count > 0,
            $"The expected [{FakeNames.Of(type)}] job was not dispatched.");
        var rest = expectedChain.Skip(1).ToList();
        Check.That(_commands.Of(type, callback).Any(job => ChainMatches(job, rest)), "The expected chain was not dispatched.");
    }

    /// <summary><c>assertDispatchedWithoutChain($command, $callback)</c>.</summary>
    public void AssertDispatchedWithoutChain<TJob>(Func<TJob, bool>? callback = null) where TJob : Job
    {
        var dispatched = Dispatched(callback);
        Check.That(dispatched.Count > 0, $"The expected [{Name<TJob>()}] job was not dispatched.");
        Check.That(dispatched.Any(job => Chains.Matches(job, [])), "The expected chain was not dispatched.");
    }

    /// <summary><c>assertNothingChained()</c>: as in Laravel, the same as <see cref="AssertNothingDispatched"/>.</summary>
    public void AssertNothingChained() => AssertNothingDispatched();

    /// <summary><c>assertNothingPlaced()</c>: nothing dispatched (<see cref="AssertNothingDispatched"/>) and nothing batched.</summary>
    public void AssertNothingPlaced()
    {
        AssertNothingDispatched();
        AssertNothingBatched();
    }

    // ------------------------------------------------------------------ batches

    /// <summary><c>assertBatched($callback)</c>: a recorded batch passes <paramref name="callback"/>.</summary>
    public void AssertBatched(Func<PendingBatch, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Check.That(Batched(callback).Count > 0, "The expected batch was not dispatched.");
    }

    /// <summary>
    /// <c>assertBatched([$jobs])</c>: a recorded batch has exactly these jobs, in order, compared as
    /// <see cref="PendingBatchInspection.HasJobs"/> compares them.
    /// </summary>
    public void AssertBatched(params object[] expectedJobs)
    {
        ArgumentNullException.ThrowIfNull(expectedJobs);
        AssertBatched(batch => batch.HasJobs(expectedJobs));
    }

    /// <summary><c>assertBatchCount($count)</c>: PHPUnit's <c>assertCount</c> on the recorded batches.</summary>
    public void AssertBatchCount(int count)
    {
        int actual;
        lock (_gate)
            actual = _batches.Count;
        Check.That(actual == count, $"Failed asserting that actual size {actual} matches expected size {count}.");
    }

    /// <summary><c>assertNothingBatched()</c>: lists the jobs of the batches recorded.</summary>
    public void AssertNothingBatched()
    {
        List<PendingBatch> batches;
        lock (_gate)
            batches = [.. _batches];
        var names = string.Join("\n- ", batches.SelectMany(static b => b.Jobs).SelectMany(static item => item.Jobs).Select(static job => FakeNames.Of(job.GetType())));
        Check.That(batches.Count == 0, $"The following batched jobs were dispatched unexpectedly:\n\n- {names}\n");
    }

    // ------------------------------------------------------------------ inspection

    /// <summary><c>dispatched($command, $callback)</c>: the dispatched list's <typeparamref name="TJob"/> jobs.</summary>
    public IReadOnlyList<TJob> Dispatched<TJob>(Func<TJob, bool>? callback = null) where TJob : Job => _commands.Of(callback);

    /// <summary><c>dispatchedSync($command, $callback)</c>.</summary>
    public IReadOnlyList<TJob> DispatchedSync<TJob>(Func<TJob, bool>? callback = null) where TJob : Job => _sync.Of(callback);

    /// <summary><c>dispatchedAfterResponse($command, $callback)</c>.</summary>
    public IReadOnlyList<TJob> DispatchedAfterResponse<TJob>(Func<TJob, bool>? callback = null) where TJob : Job => _afterResponse.Of(callback);

    /// <summary><c>batched($callback)</c>: the recorded batches that pass the callback.</summary>
    public IReadOnlyList<PendingBatch> Batched(Func<PendingBatch, bool>? callback = null)
    {
        lock (_gate)
            return [.. _batches.Where(callback ?? (static _ => true))];
    }

    /// <summary><c>dispatchedBatches()</c>: every recorded batch, in order.</summary>
    public IReadOnlyList<PendingBatch> DispatchedBatches() => Batched();

    /// <summary><c>hasDispatched($command)</c>.</summary>
    public bool HasDispatched<TJob>() where TJob : Job => _commands.Has(typeof(TJob));

    /// <summary><c>hasDispatchedSync($command)</c>.</summary>
    public bool HasDispatchedSync<TJob>() where TJob : Job => _sync.Has(typeof(TJob));

    /// <summary><c>hasDispatchedAfterResponse($command)</c>.</summary>
    public bool HasDispatchedAfterResponse<TJob>() where TJob : Job => _afterResponse.Has(typeof(TJob));

    /// <summary>Restores the application's buses.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (FakeSlots.Gate)
        {
            if (ReferenceEquals(_manager.BusFake, this))
                _manager.BusFake = LivePrevious();
        }
    }

    // The fake below this one that is still live: a fake disposed out of order is skipped, never reinstalled.
    private IBusFakeSeam? LivePrevious()
    {
        var previous = _previous;
        while (previous is BusFake { _disposed: true } disposed)
            previous = disposed._previous;
        return previous;
    }

    // ------------------------------------------------------------------ the seam

    bool IBusFakeSeam.Record(BusFakeKind kind, Job job)
    {
        if (!ShouldFake(job))
            return false;
        (kind switch
        {
            BusFakeKind.Sync => _sync,
            BusFakeKind.AfterResponse => _afterResponse,
            _ => _commands,
        }).Add(job);
        return true;
    }

    // Laravel's recordPendingBatch: the batch is kept and stored in a fake repository, with its jobs counted.
    async ValueTask<Batch> IBusFakeSeam.RecordBatchAsync(PendingBatch batch, CancellationToken ct)
    {
        lock (_gate)
            _batches.Add(batch);
        var stored = await _batchRepository.StoreAsync(batch, ct).ConfigureAwait(false);
        await _batchRepository.IncrementTotalJobsAsync(stored.Id, batch.Jobs.Count, ct).ConfigureAwait(false);
        return await _batchRepository.FindAsync(stored.Id, ct).ConfigureAwait(false) ?? stored;
    }

    ValueTask<Batch?> IBusFakeSeam.FindBatchAsync(string batchId, CancellationToken ct) => _batchRepository.FindAsync(batchId, ct);

    // Laravel's shouldFakeJob: never a job in except() (exact class or closure); every job without a list; else one on it.
    private bool ShouldFake(Job job)
    {
        lock (_gate)
        {
            var type = job.GetType();
            var name = FakeNames.Of(type);
            if (_jobsToDispatch.Any(f => f.MatchesExactly(type, name, job)))
                return false;
            return _jobsToFake.Count == 0 || _jobsToFake.Any(f => f.MatchesExactly(type, name, job));
        }
    }

    // Laravel's assertDispatchedWithChainOfObjects, per entry.
    private bool ChainMatches(Job job, IReadOnlyList<object> expected)
    {
        var chained = job.ChainedJobs ?? [];
        if (chained.Count != expected.Count)
            return false;
        for (var i = 0; i < chained.Count; i++)
        {
            var matches = expected[i] switch
            {
                Type type => QueueRegistry.CommandNameOf(chained[i]) == (QueueRegistry.Find(type)?.Name ?? FakeNames.Of(type)),
                string name => QueueRegistry.CommandNameOf(chained[i]) == name,
                Job instance => QueueRegistry.SerializeCommand(instance) == chained[i],
                Func<Job, bool> callback => callback(Unserialize(chained[i])),
                _ => throw new ArgumentException("A chain entry is a job class (a Type or its name), a job, or a Func<Job, bool>.", nameof(expected)),
            };
            if (!matches)
                return false;
        }
        return true;
    }

    private Job Unserialize(string serialized)
        => (Job)QueueRegistry.DeserializeCommandAsync(serialized, new QueueInvocation(_services, CancellationToken.None)).AsTask().GetAwaiter().GetResult();

    // Laravel's resetChainPropertiesToDefaults, then serialize().
    private static string SerializedWithoutChain(Job job)
    {
        var (chained, connection, queue, catches) = (job.ChainedJobs, job.ChainConnection, job.ChainQueue, job.ChainCatchCallbacks);
        try
        {
            job.ChainedJobs = null;
            job.ChainConnection = null;
            job.ChainQueue = null;
            job.ChainCatchCallbacks = null;
            return QueueRegistry.SerializeCommand(job);
        }
        finally
        {
            (job.ChainedJobs, job.ChainConnection, job.ChainQueue, job.ChainCatchCallbacks) = (chained, connection, queue, catches);
        }
    }

    private static string Name<TJob>() => FakeNames.Of(typeof(TJob));

    /// <summary>One of the fake's lists: jobs by exact class, classes in the order first recorded.</summary>
    private sealed class Recorder
    {
        private readonly Lock _gate = new();
        private readonly List<Type> _order = [];
        private readonly Dictionary<Type, List<Job>> _jobs = [];

        public void Add(Job job)
        {
            lock (_gate)
            {
                var type = job.GetType();
                if (!_jobs.TryGetValue(type, out var list))
                {
                    _jobs[type] = list = [];
                    _order.Add(type);
                }
                list.Add(job);
            }
        }

        public bool Has(Type type)
        {
            lock (_gate)
                return _jobs.ContainsKey(type);
        }

        public List<string> Names()
        {
            lock (_gate)
                return [.. _order.Select(FakeNames.Of)];
        }

        public List<Job> Of(Type type, Func<Job, bool>? callback)
        {
            List<Job> list;
            lock (_gate)
                list = _jobs.TryGetValue(type, out var found) ? [.. found] : [];
            return callback is null ? list : [.. list.Where(callback)];
        }

        public IReadOnlyList<TJob> Of<TJob>(Func<TJob, bool>? callback) where TJob : Job
            => [.. Of(typeof(TJob), callback is null ? null : job => callback((TJob)job)).Cast<TJob>()];
    }
}

/// <summary>
/// Laravel's <c>PendingBatchFake</c> inspection, on a batch <see cref="BusFake"/> recorded: <c>hasThenCallbacks()</c>,
/// <c>hasCatchCallbacks()</c>, <c>hasFinallyCallbacks()</c>, <c>hasProgressCallbacks()</c> and <c>allowsFailures()</c>.
/// The jobs, name, connection and queue are <see cref="PendingBatch.Jobs"/>, <see cref="PendingBatch.Name"/> and
/// <see cref="PendingBatch.Options"/>.
/// </summary>
public static class PendingBatchInspection
{
    public static bool HasThenCallbacks(this PendingBatch batch) => (batch ?? throw new ArgumentNullException(nameof(batch))).Options.Then.Count > 0;

    public static bool HasCatchCallbacks(this PendingBatch batch) => (batch ?? throw new ArgumentNullException(nameof(batch))).Options.Catch.Count > 0;

    public static bool HasFinallyCallbacks(this PendingBatch batch) => (batch ?? throw new ArgumentNullException(nameof(batch))).Options.Finally.Count > 0;

    public static bool HasProgressCallbacks(this PendingBatch batch) => (batch ?? throw new ArgumentNullException(nameof(batch))).Options.Progress.Count > 0;

    public static bool AllowsFailures(this PendingBatch batch) => (batch ?? throw new ArgumentNullException(nameof(batch))).Options.AllowFailures;

    /// <summary>
    /// <c>hasJobs($expectedJobs)</c>: the batch has exactly these jobs, in order. An entry is a class (a
    /// <see cref="Type"/>, compared with the job's exact class), a job (compared by its serialized form, as Laravel
    /// compares <c>serialize()</c>), or a <c>Func&lt;Job, bool&gt;</c> (Laravel's closure). A chain inside the batch
    /// matches only an <c>object[]</c> of the same jobs, compared serialized, as Laravel compares the serialized arrays.
    /// </summary>
    public static bool HasJobs(this PendingBatch batch, params object[] expectedJobs)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(expectedJobs);
        return batch.Jobs.Count == expectedJobs.Length
            && batch.Jobs.Zip(expectedJobs).All(static pair => pair.First.IsChain
                ? pair.Second is object[] chain && chain.Length == pair.First.Jobs.Count && pair.First.Jobs.Zip(chain).All(static p => p.Second is Job && Matches(p.First, p.Second))
                : Matches(pair.First.Jobs[0], pair.Second));

        static bool Matches(Job job, object expected) => expected switch
        {
            Type type => job.GetType() == type,
            Job instance => QueueRegistry.SerializeCommand(instance) == QueueRegistry.SerializeCommand(job),
            Func<Job, bool> callback => callback(job),
            _ => false,
        };
    }
}
