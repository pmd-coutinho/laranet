using System.Text.Json.Serialization;
using LaraNet.Core.Cache;
using LaraNet.Core.Cache.Events;
using LaraNet.Core.Events;
using Npgsql;

// M13 AOT proof: typed values through the array, file and database stores, with no reflection-based JSON.
var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

var events = new EventDispatcher();
var hits = 0;
events.Listen<CacheHit>(_ => Interlocked.Increment(ref hits));
var context = new CacheContext(TimeProvider.System, new CacheSerializer([ProofJsonContext.Default]), events);

var directory = Path.Combine(Path.GetTempPath(), "laranet-cache-aot-" + Guid.NewGuid().ToString("N"));
var connectionString = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING") ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";
var schema = "laranet_cache_aot_" + Guid.NewGuid().ToString("N");

await using (var admin = new NpgsqlConnection(connectionString))
{
    await admin.OpenAsync();
    await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin);
    await create.ExecuteNonQueryAsync();
}

var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
await using var dataSource = new NpgsqlSlimDataSourceBuilder(scoped).Build();
try
{
    var database = new DatabaseStore(dataSource);
    await database.EnsureTablesAsync();

    foreach (var (name, store) in new (string, ICacheStore)[] { ("array", new ArrayStore()), ("file", new FileStore(directory)), ("database", database) })
    {
        var cache = new CacheRepository(store, name, context);
        var post = new ProofPost("aot", "Native <AOT>", 3, ["cache", "json"]);
        Check(await cache.PutAsync("post", post, 60), $"{name}: put");
        var read = await cache.GetAsync<ProofPost>("post");
        Check(read is { Slug: "aot", Title: "Native <AOT>", Views: 3 } && read.Tags.SequenceEqual(post.Tags), $"{name}: typed round trip");
        Check(await cache.RememberAsync("list", 60, () => new List<ProofPost> { post }) is [{ Slug: "aot" }], $"{name}: remember a list");
        Check(await cache.AddAsync("once", 1, 60) && !await cache.AddAsync("once", 2, 60), $"{name}: add");
        Check(await cache.IncrementAsync("once", 4) == 5, $"{name}: increment");
        Check(await cache.FlexibleAsync("flex", 10, 20, _ => new ValueTask<double>(1.5)) == 1.5, $"{name}: flexible");

        var held = cache.Lock("job", 10);
        Check(await held.GetAsync() && !await cache.Lock("job", 10).GetAsync(), $"{name}: lock is exclusive");
        Check(await cache.RestoreLock("job", held.Owner).ReleaseAsync(), $"{name}: restored lock releases");

        var limiter = new RateLimiter(cache);
        await limiter.HitAsync("login:ada", 60);
        Check(await limiter.TooManyAttemptsAsync("login:ada", 1) && await limiter.AvailableInAsync("login:ada") > 0, $"{name}: rate limiter");

        if (cache.SupportsTags)
        {
            await cache.Tags("posts").PutAsync("tagged", post, 60);
            await cache.Tags("posts").FlushAsync();
            Check(await cache.Tags("posts").GetAsync<ProofPost>("tagged") is null, $"{name}: tags");
        }
        Check(await cache.ForgetAsync("post") && await cache.MissingAsync("post"), $"{name}: forget");
        Check(await cache.FlushAsync(), $"{name}: flush");
    }
    Check(hits > 0, "events dispatched");
}
finally
{
    if (Directory.Exists(directory))
        Directory.Delete(directory, recursive: true);
    await using var admin = new NpgsqlConnection(connectionString);
    await admin.OpenAsync();
    await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
    await drop.ExecuteNonQueryAsync();
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("FAILED: " + string.Join("; ", failures));
    return 1;
}
Console.WriteLine("OK: array, file and database stores with source-generated JSON, locks, tags, flexible, rate limiter and events");
return 0;

public sealed record ProofPost(string Slug, string Title, int Views, string[] Tags);

[JsonSerializable(typeof(ProofPost))]
[JsonSerializable(typeof(List<ProofPost>))]
public sealed partial class ProofJsonContext : JsonSerializerContext;
