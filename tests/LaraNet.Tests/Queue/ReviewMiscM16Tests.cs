using System.Collections.Concurrent;
using System.Collections.Immutable;
using LaraNet.Core.Cache;
using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Core.Queue.Middleware;
using LaraNet.Generators.Queue;
using LaraNet.Queue.Redis;
using LaraNet.Tests.Cache;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>RateLimited with ReleaseAfter(0): Laravel's <c>releaseAfter ?: computed</c>.</summary>
public sealed class RateLimitedZeroJob(string name) : Job, IShouldQueue
{
    public string Name { get; } = name;

    public override int? Tries => 5;

    public override IEnumerable<IJobMiddleware> Middleware() => [new RateLimited("m16-review").ReleaseAfter(0)];

    public void Handle(JobLedger ledger) => ledger.Add("zero:" + Name);
}

/// <summary>A job with its own display name, for ThrottlesExceptions' default key.</summary>
public sealed class NamedJob : Job, IShouldQueue
{
    public override string DisplayName => "Billing: send invoices";

    public void Handle()
    {
    }
}

public interface IReviewOrderEvent;

public sealed class ReviewOrderPlaced : IReviewOrderEvent;

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => provider.Entries.Enqueue((logLevel, category, formatter(state, exception)));
    }
}

/// <summary>
/// The M16 review's Redis findings (6 and the Redis half of 8) and its minor ones: 14 (middleware keys and delays),
/// 15 (in-memory failed jobs and batches next to an out-of-process driver), 17 (listener order) and 18 (LN233).
/// </summary>
public sealed class ReviewMiscM16Tests : IAsyncLifetime
{
    private const int Database = 9;
    private readonly string _prefix = "laranet_review_" + Guid.NewGuid().ToString("N")[..8] + ":";
    private ConnectionMultiplexer _redis = null!;

    public async Task InitializeAsync() => _redis = await ConnectionMultiplexer.ConnectAsync(CacheStoreFixture.RedisConfiguration + ",allowAdmin=true,connectTimeout=2000");

    public async Task DisposeAsync()
    {
        var server = _redis.GetServer(_redis.GetEndPoints()[0]);
        var db = _redis.GetDatabase(Database);
        await foreach (var key in server.KeysAsync(Database, _prefix + "*"))
            await db.KeyDeleteAsync(key);
        await _redis.DisposeAsync();
    }

    private QueueHost RedisHost(int? retryAfter, Action<QueueOptions>? configure = null, Action<IServiceCollection>? services = null) => QueueHost.Create(null, configure: q =>
    {
        q.AddRedis("redis", _ => _redis, o =>
        {
            o.Database = Database;
            o.Prefix = _prefix;
            o.RetryAfter = retryAfter;
        });
        q.Default = "redis";
        configure?.Invoke(q);
    }, services: services);

    // ---- Finding 6 -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding6_a_stale_release_does_not_put_a_second_copy_of_the_job_back()
    {
        await using var host = RedisHost(retryAfter: 1);
        await host.Bus.Dispatch(new RecordJob("once"));
        var queue = host.Queue.Connection("redis");
        var a = (await queue.PopAsync())!;
        await Task.Delay(2200);
        var b = (await queue.PopAsync())!;
        Assert.Equal(2, b.Attempts);

        await a.ReleaseAsync(0);
        Assert.True(a.ReservationLost);
        Assert.Equal(1, await queue.SizeAsync());

        await b.DeleteAsync();
        Assert.False(b.ReservationLost);
        Assert.Equal(0, await queue.SizeAsync());
        Assert.Null(await queue.PopAsync());
    }

    [Fact]
    public async Task Finding6_a_release_of_the_current_reservation_still_works()
    {
        await using var host = RedisHost(retryAfter: 90);
        await host.Bus.Dispatch(new RecordJob("again"));
        var queue = host.Queue.Connection("redis");
        var job = (await queue.PopAsync())!;
        await job.ReleaseAsync(0);
        Assert.False(job.ReservationLost);
        var again = (await queue.PopAsync())!;
        Assert.Equal(2, again.Attempts);
    }

    // ---- Finding 8, Redis --------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding8_redis_stores_before_deleting_and_a_crash_in_between_stores_the_job_once()
    {
        var failer = new InMemoryFailedJobProvider();
        await using var host = RedisHost(retryAfter: 1, configure: q =>
        {
            q.Failed = _ => failer;
            q.AddRedis("crash", _ => _redis, o =>
            {
                o.Database = Database;
                o.Prefix = _prefix + "crash:";
                o.RetryAfter = 1;
            });
        });
        await host.Bus.Dispatch(new FailingJob("between")).OnConnection("crash");
        QueuedJob.StoredAsFailed = job =>
        {
            if (job.ConnectionName == "crash")
                throw new IOException("the worker died between storing and deleting");
        };
        try
        {
            await host.DrainAsync("crash");
        }
        finally
        {
            QueuedJob.StoredAsFailed = null;
        }
        Assert.Single(await failer.AllAsync());
        Assert.Equal(1, await host.Queue.Connection("crash").ReservedSizeAsync());
        Assert.DoesNotContain("between:failed", host.Ledger.Entries);

        await Task.Delay(2200);
        await host.DrainAsync("crash");
        Assert.Single(await failer.AllAsync());
        Assert.Equal(0, await host.Queue.Connection("crash").SizeAsync());
        Assert.Equal(1, host.Ledger.Count("between:failed"));
    }

    // ---- Verification 1, V1-1 ----------------------------------------------------------------------------------

    [Fact]
    public async Task V1_1_a_stale_fail_on_redis_stores_no_failed_job()
    {
        var failer = new InMemoryFailedJobProvider();
        await using var host = RedisHost(retryAfter: 1, configure: q => q.Failed = _ => failer);
        await host.Bus.Dispatch(new RecordJob("stale-fail"));
        var queue = host.Queue.Connection("redis");
        var stale = (await queue.PopAsync())!;
        await Task.Delay(2200);
        var current = (await queue.PopAsync())!;
        Assert.Equal(2, current.Attempts);
        await current.DeleteAsync();

        stale.FailedJobs = failer;
        await stale.FailAsync(new InvalidOperationException("attempt 1 failed late"));
        Assert.True(stale.ReservationLost);
        Assert.Empty(await failer.AllAsync());
        Assert.Equal(0, await queue.SizeAsync());
    }

    // ---- Finding 14 ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding14_ThrottlesExceptions_keys_byJob_on_the_queued_job_uuid_and_by_default_on_the_display_name()
    {
        await using var host = QueueHost.Create(null);
        var job = new NamedJob();
        var queued = new SyncQueuedJob(host.Services, """{"uuid":"0f1e2d3c-aaaa-bbbb-cccc-000000000001","displayName":"x","job":"y","data":{}}""", "sync", "default");
        job.CurrentJob = queued;
        Assert.Equal("laravel_throttles_exceptions:0f1e2d3c-aaaa-bbbb-cccc-000000000001", new ThrottlesExceptions().ByJob().GetKey(job));
        Assert.Equal("laravel_throttles_exceptions:" + RateLimited.Md5("Billing: send invoices"), new ThrottlesExceptions().GetKey(job));
        Assert.Equal("p:fixed", new ThrottlesExceptions().WithPrefix("p:").By("fixed").GetKey(job));
    }

    [Fact]
    public async Task Finding14_RateLimited_ReleaseAfter_zero_means_the_computed_delay_plus_Laravels_margin()
    {
        await using var host = RedisHost(retryAfter: 90);
        host.Services.GetRequiredService<RateLimiter>().ForJobs("m16-review", _ => RateLimit.PerMinute(1).By(_prefix));
        await host.Bus.Dispatch(new RateLimitedZeroJob("one"));
        await host.Bus.Dispatch(new RateLimitedZeroJob("two"));
        await host.DrainAsync("redis");
        Assert.Equal(["zero:one"], host.Ledger.Entries);
        var delayed = await _redis.GetDatabase(Database).SortedSetRangeByRankWithScoresAsync(_prefix + "queues:default:delayed");
        var available = Assert.Single(delayed).Score;
        Assert.InRange(available - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 53, 64);
    }

    // ---- Finding 15 ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding15_in_memory_failed_jobs_and_batches_next_to_a_redis_connection_are_reported()
    {
        var logs = new CapturingLoggerProvider();
        await using (var host = RedisHost(retryAfter: 90, services: s => s.AddSingleton<ILoggerProvider>(logs)))
        {
            Assert.IsType<InMemoryFailedJobProvider>(host.Services.GetRequiredService<IFailedJobProvider>());
            Assert.IsType<InMemoryBatchRepository>(host.Services.GetRequiredService<IBatchRepository>());
        }
        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("memory", StringComparison.Ordinal)).Select(e => e.Message).ToList();
        Assert.Contains(warnings, m => m.StartsWith("Failed jobs", StringComparison.Ordinal) && m.Contains("redis", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.StartsWith("Batches", StringComparison.Ordinal));

        var quiet = new CapturingLoggerProvider();
        await using (var host = RedisHost(retryAfter: 90, configure: q => q.UseInMemoryFailedJobs().UseInMemoryBatches(), services: s => s.AddSingleton<ILoggerProvider>(quiet)))
        {
            host.Services.GetRequiredService<IFailedJobProvider>();
            host.Services.GetRequiredService<IBatchRepository>();
        }
        Assert.DoesNotContain(quiet.Entries, e => e.Level == LogLevel.Warning);
    }

    // ---- Finding 17 ------------------------------------------------------------------------------------------

    [Fact]
    public void Finding17_listeners_run_exact_then_wildcard_then_interface_as_in_Laravel()
    {
        var events = new EventDispatcher();
        var seen = new List<string>();
        events.Listen<IReviewOrderEvent>(_ => seen.Add("interface"));
        events.Listen(typeof(ReviewOrderPlaced).FullName![..^6] + "*", (_, _) => seen.Add("wildcard"));
        events.Listen<ReviewOrderPlaced>(_ => seen.Add("exact"));
        events.Dispatch(new ReviewOrderPlaced());
        Assert.Equal(["exact", "wildcard", "interface"], seen);
    }

    // ---- Finding 18 ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding18_LN233_warns_on_a_dispatch_that_is_never_sent()
    {
        _ = typeof(Job);
        var source = """
            using System.Threading.Tasks;
            using LaraNet.Core.Queue;
            namespace App;

            public static class Uses
            {
                public static ValueTask NotAsync(IBus bus, Job job)
                {
                    bus.Dispatch(job).OnQueue("q");
                    _ = bus.Chain([job]);
                    bus.Batch([job]);
                    return default;
                }

                public static async Task Sent(IBus bus, Job job)
                {
                    await bus.Dispatch(job);
                    var pending = bus.Dispatch(job);
                    await pending.SendAsync();
                    await bus.Chain([job]);
                    await bus.Batch([job]).DispatchAsync();
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "Ln233App",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new UnsentDispatchAnalyzer())).GetAnalyzerDiagnosticsAsync();
        Assert.Equal(3, diagnostics.Count(static d => d.Id == "LN233" && d.Severity == DiagnosticSeverity.Warning));
        Assert.All(diagnostics, static d => Assert.Equal("LN233", d.Id));
        Assert.Contains(diagnostics, static d => d.GetMessage().Contains("PendingDispatch", StringComparison.Ordinal) && d.GetMessage().Contains("SendAsync()", StringComparison.Ordinal));
    }
}
