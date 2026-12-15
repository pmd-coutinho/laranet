namespace LaraNet.Core.Cache.Events;

/// <summary>
/// The base of Laravel 12's cache events (<c>Illuminate\Cache\Events\CacheEvent</c>). <see cref="StoreName"/> is the
/// configured store name (null for a repository built without one); <see cref="Tags"/> is empty unless the operation
/// ran on a <see cref="TaggedCache"/>. Values are the stored JSON text, not a typed object.
/// </summary>
public abstract record CacheEvent(string? StoreName, string Key)
{
    public IReadOnlyList<string> Tags { get; init; } = [];
}

public sealed record RetrievingKey(string? StoreName, string Key) : CacheEvent(StoreName, Key);

public sealed record RetrievingManyKeys(string? StoreName, IReadOnlyList<string> Keys) : CacheEvent(StoreName, Keys.Count > 0 ? Keys[0] : string.Empty);

/// <summary>A key was found. <see cref="Value"/> is its JSON text.</summary>
public sealed record CacheHit(string? StoreName, string Key, string Value) : CacheEvent(StoreName, Key);

public sealed record CacheMissed(string? StoreName, string Key) : CacheEvent(StoreName, Key);

/// <summary>About to write. <see cref="Seconds"/> is null for a key stored forever.</summary>
public sealed record WritingKey(string? StoreName, string Key, string Value, int? Seconds) : CacheEvent(StoreName, Key);

public sealed record WritingManyKeys(string? StoreName, IReadOnlyList<string> Keys, IReadOnlyList<string> Values, int? Seconds)
    : CacheEvent(StoreName, Keys.Count > 0 ? Keys[0] : string.Empty);

public sealed record KeyWritten(string? StoreName, string Key, string Value, int? Seconds) : CacheEvent(StoreName, Key);

public sealed record KeyWriteFailed(string? StoreName, string Key, string Value, int? Seconds) : CacheEvent(StoreName, Key);

public sealed record ForgettingKey(string? StoreName, string Key) : CacheEvent(StoreName, Key);

public sealed record KeyForgotten(string? StoreName, string Key) : CacheEvent(StoreName, Key);

public sealed record KeyForgetFailed(string? StoreName, string Key) : CacheEvent(StoreName, Key);

/// <summary>Laravel's flush events are not tied to a key; <see cref="CacheEvent.Key"/> is empty.</summary>
public sealed record CacheFlushing(string? StoreName) : CacheEvent(StoreName, string.Empty);

public sealed record CacheFlushed(string? StoreName) : CacheEvent(StoreName, string.Empty);

public sealed record CacheFlushFailed(string? StoreName) : CacheEvent(StoreName, string.Empty);

/// <summary>A store in a failover chain threw; the next store was tried. Fired once per failing streak.</summary>
public sealed record CacheFailedOver(string StoreName, Exception Exception);
