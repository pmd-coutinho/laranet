using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Pagination;
using LaraNet.Data.Eloquent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.FinalRound.Benchmarks;

public sealed class BenchArticle
{
    public long Id { get; set; }
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public int Views { get; set; }
    public DateTime PublishedAt { get; set; }
}

public sealed record ManualPageDto(
    [property: JsonPropertyName("current_page")] int CurrentPage,
    [property: JsonPropertyName("data")] IReadOnlyList<BenchArticle> Data,
    [property: JsonPropertyName("per_page")] int PerPage,
    [property: JsonPropertyName("total")] long Total,
    [property: JsonPropertyName("last_page")] int LastPage);

public sealed record ManualSimpleDto(
    [property: JsonPropertyName("current_page")] int CurrentPage,
    [property: JsonPropertyName("data")] IReadOnlyList<BenchArticle> Data,
    [property: JsonPropertyName("per_page")] int PerPage,
    [property: JsonPropertyName("has_more")] bool HasMore);

public sealed record ManualCursorDto(
    [property: JsonPropertyName("data")] IReadOnlyList<BenchArticle> Data,
    [property: JsonPropertyName("per_page")] int PerPage,
    [property: JsonPropertyName("next_id")] long? NextId);

public sealed record BenchGcStats(long TotalAllocatedBytes, int Gen0, int Gen1, int Gen2);

[JsonSerializable(typeof(BenchArticle))]
[JsonSerializable(typeof(ManualPageDto))]
[JsonSerializable(typeof(ManualSimpleDto))]
[JsonSerializable(typeof(ManualCursorDto))]
[JsonSerializable(typeof(LengthAwarePaginator<BenchArticle>))]
[JsonSerializable(typeof(Paginator<BenchArticle>))]
[JsonSerializable(typeof(CursorPaginator<BenchArticle>))]
[JsonSerializable(typeof(BenchGcStats))]
public partial class M23JsonContext : JsonSerializerContext;

public sealed class M23BenchDbContext(DbContextOptions<M23BenchDbContext> options) : DbContext(options)
{
    public DbSet<BenchArticle> Articles => Set<BenchArticle>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BenchArticle>(e =>
        {
            e.ToTable("bench_articles");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Slug).HasColumnName("slug").HasMaxLength(128).IsRequired();
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(256).IsRequired();
            e.Property(x => x.Author).HasColumnName("author").HasMaxLength(64).IsRequired();
            e.Property(x => x.Views).HasColumnName("views");
            e.Property(x => x.PublishedAt).HasColumnName("published_at");
            e.HasIndex(x => x.Slug).IsUnique();
        });
    }
}

internal sealed class QueryCounterInterceptor : DbCommandInterceptor
{
    public int Count;

    public override InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
        System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result)
    {
        Interlocked.Increment(ref Count);
        return result;
    }

    public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
        System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Count);
        return ValueTask.FromResult(result);
    }
}

internal static class M23DatabaseHelper
{
    public const int TotalRows = 10_000;
    public const int PerPage = 15;
    public const long DeepCursorAfterId = TotalRows - (199 * PerPage) + 1; // 7016 -> returns IDs 7015..7001

    public static string EncodeDeepCursor()
        => new Cursor(new Dictionary<string, object?> { ["id"] = DeepCursorAfterId }, pointsToNextItems: true).Encode();

    public static void ConfigureProvider(DbContextOptionsBuilder options, string provider, string connectionString, QueryCounterInterceptor? counter = null)
    {
        if (provider == "pg")
            options.UseNpgsql(connectionString);
        else if (provider == "sqlite")
            options.UseSqlite(connectionString);
        else
            throw new ArgumentException("Unknown provider: " + provider);

        if (counter is not null)
            options.AddInterceptors(counter);
    }

    public static async Task EnsureSeededAsync(string provider, string connectionString)
    {
        var builder = new DbContextOptionsBuilder<M23BenchDbContext>();
        ConfigureProvider(builder, provider, connectionString);
        await using var db = new M23BenchDbContext(builder.Options);
        await db.Database.EnsureCreatedAsync();

        if (provider == "sqlite")
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
        }

        var existing = await db.Articles.LongCountAsync();
        if (existing == TotalRows)
            return;

        if (existing > 0)
        {
            await db.Database.ExecuteSqlRawAsync("DELETE FROM bench_articles;");
        }

        var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        const int batchSize = 1000;
        for (var start = 1; start <= TotalRows; start += batchSize)
        {
            var batch = new List<BenchArticle>(batchSize);
            var end = Math.Min(TotalRows, start + batchSize - 1);
            for (var id = start; id <= end; id++)
            {
                batch.Add(new BenchArticle
                {
                    Id = id,
                    Slug = $"article-{id:D5}",
                    Title = $"Benchmark Article #{id:D5} on EF Core Pagination",
                    Author = $"author-{(id % 25) + 1:D2}",
                    Views = (id * 37) % 100_000,
                    PublishedAt = baseDate.AddMinutes(id),
                });
            }
            db.Articles.AddRange(batch);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        if (provider == "pg")
            await db.Database.ExecuteSqlRawAsync("ANALYZE bench_articles;");
        else
            await db.Database.ExecuteSqlRawAsync("ANALYZE;");
    }

    public static async Task VerifyQueryCountsAsync(string provider, string connectionString)
    {
        var counter = new QueryCounterInterceptor();
        var builder = new DbContextOptionsBuilder<M23BenchDbContext>();
        ConfigureProvider(builder, provider, connectionString, counter);
        await using var db = new M23BenchDbContext(builder.Options);

        var req1 = Request.Create("GET", "/articles", query: new() { ["page"] = "1" });
        counter.Count = 0;
        var p1 = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).PaginateAsync(req1, PerPage);
        if (counter.Count != 2 || p1.Count != PerPage || p1.Total != TotalRows)
            throw new InvalidOperationException($"PaginateAsync page 1 expected 2 queries / 15 items / 10000 total, got {counter.Count} / {p1.Count} / {p1.Total}");

        var req200 = Request.Create("GET", "/articles", query: new() { ["page"] = "200" });
        counter.Count = 0;
        var s200 = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).SimplePaginateAsync(req200, PerPage);
        if (counter.Count != 1 || s200.Count != PerPage || s200[0].Id != DeepCursorAfterId - 1)
            throw new InvalidOperationException($"SimplePaginateAsync page 200 expected 1 query / 15 items / first id {DeepCursorAfterId - 1}, got {counter.Count} / {s200.Count} / {s200[0].Id}");

        var encoded = EncodeDeepCursor();
        var reqCur = Request.Create("GET", "/articles", query: new() { ["cursor"] = encoded });
        counter.Count = 0;
        var c200 = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).CursorPaginateAsync(reqCur, PerPage);
        if (counter.Count != 1 || c200.Count != PerPage || c200[0].Id != DeepCursorAfterId - 1)
            throw new InvalidOperationException($"CursorPaginateAsync expected 1 query / 15 items / first id {DeepCursorAfterId - 1}, got {counter.Count} / {c200.Count} / {c200[0].Id}");
    }
}

public class M23QueryBenchmarks
{
    private DbContextOptions<M23BenchDbContext> _options = null!;
    private Request _reqPage1 = null!;
    private Request _reqPage200 = null!;
    private Request _reqCursor = null!;

    [GlobalSetup]
    public void Setup()
    {
        var provider = Environment.GetEnvironmentVariable("M23_PROVIDER") ?? "sqlite";
        var connStr = Environment.GetEnvironmentVariable("M23_CONN")
            ?? throw new InvalidOperationException("M23_CONN must be set");

        M23DatabaseHelper.EnsureSeededAsync(provider, connStr).GetAwaiter().GetResult();
        M23DatabaseHelper.VerifyQueryCountsAsync(provider, connStr).GetAwaiter().GetResult();

        var builder = new DbContextOptionsBuilder<M23BenchDbContext>();
        M23DatabaseHelper.ConfigureProvider(builder, provider, connStr);
        _options = builder.Options;

        _reqPage1 = Request.Create("GET", "/articles", query: new() { ["page"] = "1" });
        _reqPage200 = Request.Create("GET", "/articles", query: new() { ["page"] = "200" });
        _reqCursor = Request.Create("GET", "/articles", query: new() { ["cursor"] = M23DatabaseHelper.EncodeDeepCursor() });
    }

    [Benchmark(Baseline = true)]
    public async Task<long> Manual_Paginate_Page1()
    {
        await using var db = new M23BenchDbContext(_options);
        var q = db.Articles.AsNoTracking();
        var total = await q.LongCountAsync();
        var items = await q.OrderByDescending(a => a.Id).Take(15).ToListAsync();
        return total + items.Count;
    }

    [Benchmark]
    public async Task<long> LaraNet_Paginate_Page1()
    {
        await using var db = new M23BenchDbContext(_options);
        var page = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).PaginateAsync(_reqPage1, 15);
        return page.Total + page.Count;
    }

    [Benchmark]
    public async Task<long> Manual_Paginate_Page200()
    {
        await using var db = new M23BenchDbContext(_options);
        var q = db.Articles.AsNoTracking();
        var total = await q.LongCountAsync();
        var items = await q.OrderByDescending(a => a.Id).Skip(199 * 15).Take(15).ToListAsync();
        return total + items.Count;
    }

    [Benchmark]
    public async Task<long> LaraNet_Paginate_Page200()
    {
        await using var db = new M23BenchDbContext(_options);
        var page = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).PaginateAsync(_reqPage200, 15);
        return page.Total + page.Count;
    }

    [Benchmark]
    public async Task<int> Manual_SimplePaginate_Page200()
    {
        await using var db = new M23BenchDbContext(_options);
        var items = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).Skip(199 * 15).Take(16).ToListAsync();
        return items.Count > 15 ? 15 : items.Count;
    }

    [Benchmark]
    public async Task<int> LaraNet_SimplePaginate_Page200()
    {
        await using var db = new M23BenchDbContext(_options);
        var page = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).SimplePaginateAsync(_reqPage200, 15);
        return page.Count;
    }

    [Benchmark]
    public async Task<int> Manual_Cursor_Deep()
    {
        await using var db = new M23BenchDbContext(_options);
        var after = M23DatabaseHelper.DeepCursorAfterId;
        var items = await db.Articles.AsNoTracking()
            .Where(a => a.Id < after)
            .OrderByDescending(a => a.Id)
            .Take(16)
            .ToListAsync();
        return items.Count > 15 ? 15 : items.Count;
    }

    [Benchmark]
    public async Task<int> LaraNet_Cursor_Deep()
    {
        await using var db = new M23BenchDbContext(_options);
        var page = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).CursorPaginateAsync(_reqCursor, 15);
        return page.Count;
    }
}

internal static class M23HttpServer
{
    public static async Task<int> RunAsync(string[] args)
    {
        var provider = args[0];
        var connStr = args[1];
        var port = int.Parse(args[2], CultureInfo.InvariantCulture);

        await M23DatabaseHelper.EnsureSeededAsync(provider, connStr);
        await M23DatabaseHelper.VerifyQueryCountsAsync(provider, connStr);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

        var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddDbContextPool<M23BenchDbContext>(o => M23DatabaseHelper.ConfigureProvider(o, provider, connStr), poolSize: 64);
            })
            .WithRoutes(r => r.Map(g =>
            {
                g.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("OK")));
                g.Post("/_bench/shutdown", (_, _) =>
                {
                    _ = Task.Run(async () => { await Task.Delay(50); cts.Cancel(); });
                    return ValueTask.FromResult(Response.Text("BYE"));
                });
                g.Get("/_bench/gc", static (_, _) => ValueTask.FromResult(Response.Json(
                    new BenchGcStats(GC.GetTotalAllocatedBytes(precise: true), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)),
                    M23JsonContext.Default.BenchGcStats)));

                g.Get("/manual/paginate", static async (sp, req) =>
                {
                    var page = int.TryParse(req.Query("page"), out var p) && p > 0 ? p : 1;
                    var db = sp.GetRequiredService<M23BenchDbContext>();
                    var q = db.Articles.AsNoTracking();
                    var total = await q.LongCountAsync(req.Aborted);
                    var offset = (page - 1) * M23DatabaseHelper.PerPage;
                    var items = offset == 0
                        ? await q.OrderByDescending(a => a.Id).Take(M23DatabaseHelper.PerPage).ToListAsync(req.Aborted)
                        : await q.OrderByDescending(a => a.Id).Skip(offset).Take(M23DatabaseHelper.PerPage).ToListAsync(req.Aborted);
                    var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)M23DatabaseHelper.PerPage));
                    return Response.Json(new ManualPageDto(page, items, M23DatabaseHelper.PerPage, total, lastPage), M23JsonContext.Default.ManualPageDto);
                });

                g.Get("/laranet/paginate", static async (sp, req) =>
                {
                    var db = sp.GetRequiredService<M23BenchDbContext>();
                    var result = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).PaginateAsync(req, M23DatabaseHelper.PerPage, ct: req.Aborted);
                    return Response.Json(result, M23JsonContext.Default.LengthAwarePaginatorBenchArticle);
                });

                g.Get("/manual/simple", static async (sp, req) =>
                {
                    var page = int.TryParse(req.Query("page"), out var p) && p > 0 ? p : 1;
                    var db = sp.GetRequiredService<M23BenchDbContext>();
                    var offset = (page - 1) * M23DatabaseHelper.PerPage;
                    var rows = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).Skip(offset).Take(M23DatabaseHelper.PerPage + 1).ToListAsync(req.Aborted);
                    var hasMore = rows.Count > M23DatabaseHelper.PerPage;
                    if (hasMore) rows.RemoveAt(rows.Count - 1);
                    return Response.Json(new ManualSimpleDto(page, rows, M23DatabaseHelper.PerPage, hasMore), M23JsonContext.Default.ManualSimpleDto);
                });

                g.Get("/laranet/simple", static async (sp, req) =>
                {
                    var db = sp.GetRequiredService<M23BenchDbContext>();
                    var result = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).SimplePaginateAsync(req, M23DatabaseHelper.PerPage, ct: req.Aborted);
                    return Response.Json(result, M23JsonContext.Default.PaginatorBenchArticle);
                });

                g.Get("/manual/cursor", static async (sp, req) =>
                {
                    var after = long.TryParse(req.Query("after"), out var a) ? a : M23DatabaseHelper.DeepCursorAfterId;
                    var db = sp.GetRequiredService<M23BenchDbContext>();
                    var rows = await db.Articles.AsNoTracking()
                        .Where(x => x.Id < after)
                        .OrderByDescending(x => x.Id)
                        .Take(M23DatabaseHelper.PerPage + 1)
                        .ToListAsync(req.Aborted);
                    var hasMore = rows.Count > M23DatabaseHelper.PerPage;
                    if (hasMore) rows.RemoveAt(rows.Count - 1);
                    long? nextId = hasMore && rows.Count > 0 ? rows[^1].Id : null;
                    return Response.Json(new ManualCursorDto(rows, M23DatabaseHelper.PerPage, nextId), M23JsonContext.Default.ManualCursorDto);
                });

                g.Get("/laranet/cursor", static async (sp, req) =>
                {
                    var db = sp.GetRequiredService<M23BenchDbContext>();
                    var result = await db.Articles.AsNoTracking().OrderByDescending(a => a.Id).CursorPaginateAsync(req, M23DatabaseHelper.PerPage, ct: req.Aborted);
                    return Response.Json(result, M23JsonContext.Default.CursorPaginatorBenchArticle);
                });
            }))
            .Build();

        try { await app.RunAsync(port, cts.Token); }
        catch (OperationCanceledException) { }

        await app.DisposeAsync();
        return 0;
    }
}

internal static class PairedHttpRunner
{
    public sealed record ScenarioPair(string Name, string BaselinePath, string CandidatePath);
    public sealed record EndpointStats(double Rps, double P50Ms, double P95Ms, double P99Ms, double BytesPerReq, int Gen0, int Errors, long Count);

    public static async Task<int> RunPairsAsync(
        string title,
        string baseUrl,
        IReadOnlyList<ScenarioPair> pairs,
        int concurrency,
        int warmupSec,
        int durationSec,
        int rounds)
    {
        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = Math.Max(64, concurrency * 2),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };

        // Validate every endpoint once before timing.
        foreach (var pair in pairs)
        {
            using var r1 = await client.GetAsync(pair.BaselinePath);
            r1.EnsureSuccessStatusCode();
            using var r2 = await client.GetAsync(pair.CandidatePath);
            r2.EnsureSuccessStatusCode();
        }

        Console.WriteLine($"# {title} ({rounds} interleaved pairs, c={concurrency}, warmup={warmupSec}s, duration={durationSec}s)");
        var results = pairs.ToDictionary(p => p.Name, _ => new List<(EndpointStats Base, EndpointStats Cand)>());

        for (var r = 1; r <= rounds; r++)
        {
            var reversed = r % 2 == 0;
            Console.WriteLine($"\n## Pair {r} ({(reversed ? "reversed: candidate -> baseline" : "forward: baseline -> candidate")})");
            Console.WriteLine("| Scenario | Side | RPS | P50 (ms) | P95 (ms) | P99 (ms) | B/req | Gen0 | Errors |");
            Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var pair in pairs)
            {
                EndpointStats b, c;
                if (!reversed)
                {
                    b = await MeasureEndpointAsync(client, pair.BaselinePath, concurrency, warmupSec, durationSec);
                    c = await MeasureEndpointAsync(client, pair.CandidatePath, concurrency, warmupSec, durationSec);
                }
                else
                {
                    c = await MeasureEndpointAsync(client, pair.CandidatePath, concurrency, warmupSec, durationSec);
                    b = await MeasureEndpointAsync(client, pair.BaselinePath, concurrency, warmupSec, durationSec);
                }
                results[pair.Name].Add((b, c));
                Console.WriteLine(FormattableString.Invariant($"| {pair.Name} | baseline | {b.Rps:F1} | {b.P50Ms:F3} | {b.P95Ms:F3} | {b.P99Ms:F3} | {b.BytesPerReq:F0} | {b.Gen0} | {b.Errors} |"));
                Console.WriteLine(FormattableString.Invariant($"| {pair.Name} | candidate | {c.Rps:F1} | {c.P50Ms:F3} | {c.P95Ms:F3} | {c.P99Ms:F3} | {c.BytesPerReq:F0} | {c.Gen0} | {c.Errors} |"));
            }
        }

        Console.WriteLine("\n## Median of Paired Ratios");
        Console.WriteLine("| Scenario | Base RPS | Cand RPS | Throughput | Base P99 (ms) | Cand P99 (ms) | P99 Ratio | Base B/req | Cand B/req | Alloc Delta | Errors |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var pair in pairs)
        {
            var list = results[pair.Name];
            var baseRps = Median(list.Select(x => x.Base.Rps));
            var candRps = Median(list.Select(x => x.Cand.Rps));
            var rpsRatio = Median(list.Select(x => x.Cand.Rps / x.Base.Rps * 100.0));
            var baseP99 = Median(list.Select(x => x.Base.P99Ms));
            var candP99 = Median(list.Select(x => x.Cand.P99Ms));
            var p99Ratio = Median(list.Select(x => x.Cand.P99Ms / x.Base.P99Ms));
            var baseAlloc = Median(list.Select(x => x.Base.BytesPerReq));
            var candAlloc = Median(list.Select(x => x.Cand.BytesPerReq));
            var allocDelta = Median(list.Select(x => x.Cand.BytesPerReq - x.Base.BytesPerReq));
            var errs = list.Sum(x => x.Base.Errors + x.Cand.Errors);
            Console.WriteLine(FormattableString.Invariant(
                $"| {pair.Name} | {baseRps:F0} | {candRps:F0} | **{rpsRatio:F1}%** | {baseP99:F3} | {candP99:F3} | **{p99Ratio:F3}×** | {baseAlloc:F0} | {candAlloc:F0} | {allocDelta:+0;-0;0} B | {errs} |"));
        }
        return 0;
    }

    private static async Task<EndpointStats> MeasureEndpointAsync(HttpClient client, string path, int concurrency, int warmupSec, int durationSec)
    {
        // Warmup
        await RunPhaseAsync(client, path, concurrency, TimeSpan.FromSeconds(warmupSec), recordLatencies: false);
        var gcBefore = await GetGcAsync(client);
        var sw = Stopwatch.StartNew();
        var (latencies, errors, count) = await RunPhaseAsync(client, path, concurrency, TimeSpan.FromSeconds(durationSec), recordLatencies: true);
        sw.Stop();
        var gcAfter = await GetGcAsync(client);

        latencies.Sort();
        var rps = count / sw.Elapsed.TotalSeconds;
        var p50 = Percentile(latencies, 0.50);
        var p95 = Percentile(latencies, 0.95);
        var p99 = Percentile(latencies, 0.99);
        var bytesPerReq = count > 0 ? Math.Max(0, gcAfter.TotalAllocatedBytes - gcBefore.TotalAllocatedBytes) / (double)count : 0;
        var gen0 = Math.Max(0, gcAfter.Gen0 - gcBefore.Gen0);
        return new EndpointStats(rps, p50, p95, p99, bytesPerReq, gen0, errors, count);
    }

    private static async Task<(List<double> Latencies, int Errors, long Count)> RunPhaseAsync(
        HttpClient client, string path, int concurrency, TimeSpan duration, bool recordLatencies)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        var tasks = new Task<(List<double> Lat, int Err, long Cnt)>[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                var lat = recordLatencies ? new List<double>(4096) : new List<double>(0);
                var errs = 0;
                long cnt = 0;
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        using var resp = await client.GetAsync(path, HttpCompletionOption.ResponseContentRead);
                        if (!resp.IsSuccessStatusCode)
                            errs++;
                        else
                        {
                            _ = await resp.Content.ReadAsByteArrayAsync();
                            cnt++;
                            if (recordLatencies)
                                lat.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                        }
                    }
                    catch
                    {
                        errs++;
                    }
                }
                return (lat, errs, cnt);
            });
        }
        var parts = await Task.WhenAll(tasks);
        var all = new List<double>(parts.Sum(p => p.Lat.Count));
        var totalErr = 0;
        long totalCnt = 0;
        foreach (var p in parts)
        {
            all.AddRange(p.Lat);
            totalErr += p.Err;
            totalCnt += p.Cnt;
        }
        return (all, totalErr, totalCnt);
    }

    private static async Task<BenchGcStats> GetGcAsync(HttpClient client)
    {
        var json = await client.GetStringAsync("/_bench/gc");
        return JsonSerializer.Deserialize(json, M23JsonContext.Default.BenchGcStats)!;
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static double Median(IEnumerable<double> values)
    {
        var s = values.OrderBy(v => v).ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2.0;
    }
}

internal static class M23HttpClientRunner
{
    public static Task<int> RunAsync(string[] args)
    {
        var label = args[0];
        var baseUrl = args[1];
        var concurrency = int.Parse(args[2], CultureInfo.InvariantCulture);
        var rounds = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 6;
        var cursor = M23DatabaseHelper.EncodeDeepCursor();
        var pairs = new PairedHttpRunner.ScenarioPair[]
        {
            new("Paginate Page 1", "/manual/paginate?page=1", "/laranet/paginate?page=1"),
            new("Paginate Page 200", "/manual/paginate?page=200", "/laranet/paginate?page=200"),
            new("SimplePaginate Page 200", "/manual/simple?page=200", "/laranet/simple?page=200"),
            new("CursorPaginate Deep (Id<7016)", $"/manual/cursor?after={M23DatabaseHelper.DeepCursorAfterId}", $"/laranet/cursor?cursor={cursor}"),
        };
        return PairedHttpRunner.RunPairsAsync($"M23 Pagination HTTP ({label})", baseUrl, pairs, concurrency, warmupSec: 2, durationSec: 5, rounds: rounds);
    }
}
