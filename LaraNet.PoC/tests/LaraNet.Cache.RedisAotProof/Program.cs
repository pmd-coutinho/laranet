using System.Text.Json.Serialization;
using LaraNet.Cache.Redis;
using LaraNet.Core.Cache;
using StackExchange.Redis;

// M13 AOT proof for the Redis store: typed values, increment, a lock, tags, flexible and the rate limiter through
// StackExchange.Redis, with no reflection-based JSON. Uses database 9 of LARANET_REDIS (127.0.0.1:6379) under its own
// prefix, and deletes its keys at the end.
var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

var endpoint = Environment.GetEnvironmentVariable("LARANET_REDIS") ?? "127.0.0.1:6379";
await using var redis = await ConnectionMultiplexer.ConnectAsync(endpoint);
var prefix = "laranet_redis_aot_" + Guid.NewGuid().ToString("N") + ":";
var context = new CacheContext(TimeProvider.System, new CacheSerializer([RedisProofJsonContext.Default]));
var cache = new CacheRepository(new RedisStore(redis, prefix, 9), "redis", context);
try
{
    var post = new RedisProofPost("aot", "Native <AOT>", 3, ["cache", "redis"]);
    Check(await cache.PutAsync("post", post, 60), "put");
    var read = await cache.GetAsync<RedisProofPost>("post");
    Check(read is { Slug: "aot", Title: "Native <AOT>", Views: 3 } && read.Tags.SequenceEqual(post.Tags), "typed round trip");
    Check(await cache.RememberAsync("list", 60, () => new List<RedisProofPost> { post }) is [{ Slug: "aot" }], "remember a list");
    Check(await cache.AddAsync("once", 1, 60) && !await cache.AddAsync("once", 2, 60), "add");
    Check(await cache.IncrementAsync("once", 4) == 5, "increment");
    Check(await cache.FlexibleAsync("flex", 10, 20, _ => new ValueTask<double>(1.5)) == 1.5, "flexible");

    var held = cache.Lock("job", 10);
    Check(await held.GetAsync() && !await cache.Lock("job", 10).GetAsync(), "lock is exclusive");
    Check(await cache.RestoreLock("job", held.Owner).ReleaseAsync(), "restored lock releases");

    var limiter = new RateLimiter(cache);
    var allowed = 0;
    for (var i = 0; i < 3; i++)
    {
        if ((await limiter.AttemptAsync("login:ada", 2, _ => new ValueTask<bool>(true), 60)).Allowed)
            allowed++;
    }
    Check(allowed == 2 && await limiter.AttemptsAsync("login:ada") == 2, "rate limiter attempt");
    Check(await limiter.TooManyAttemptsAsync("login:ada", 2) && await limiter.AvailableInAsync("login:ada") > 0, "rate limiter window");

    await cache.Tags("posts").PutAsync("tagged", post, 60);
    Check(await cache.Tags("posts").GetAsync<RedisProofPost>("tagged") is { Slug: "aot" }, "tagged read");
    await cache.Tags("posts").FlushAsync();
    Check(await cache.Tags("posts").GetAsync<RedisProofPost>("tagged") is null, "tag flush");
    Check(await cache.ForgetAsync("post") && await cache.MissingAsync("post"), "forget");
}
finally
{
    var server = redis.GetServer(redis.GetEndPoints()[0]);
    var keys = new List<RedisKey>();
    await foreach (var key in server.KeysAsync(9, prefix + "*"))
        keys.Add(key);
    if (keys.Count > 0)
        await redis.GetDatabase(9).KeyDeleteAsync([.. keys]);
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("FAILED: " + string.Join("; ", failures));
    return 1;
}
Console.WriteLine("OK: redis store with source-generated JSON, increment, lock, tags, flexible and the rate limiter");
return 0;

public sealed record RedisProofPost(string Slug, string Title, int Views, string[] Tags);

[JsonSerializable(typeof(RedisProofPost))]
[JsonSerializable(typeof(List<RedisProofPost>))]
public sealed partial class RedisProofJsonContext : JsonSerializerContext;
