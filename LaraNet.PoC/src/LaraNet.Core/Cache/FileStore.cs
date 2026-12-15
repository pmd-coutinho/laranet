using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Core.Cache;

/// <summary>
/// Laravel's <c>file</c> store. Each entry is a file at <c>{directory}/ab/cd/{sha1(key)}</c> holding a 10-digit Unix
/// expiry followed by the payload; 9999999999 is forever. Writes go to a temporary file renamed into place, so a
/// reader never sees a half-written entry. <see cref="AddAsync"/>, <see cref="IncrementAsync"/>,
/// <see cref="IncrementOrCreateAsync"/> and lock refreshes and releases hold an exclusive lock, so they are atomic
/// between processes sharing the directory. The locks are 256 fixed files, <c>{directory}/ab/.lock</c> for every entry
/// whose hash starts with <c>ab</c>, so lock files never outnumber 256 however many keys pass through. <see cref="ForgetAsync"/>
/// and <see cref="FlushAsync"/> delete under the same locks and never delete a lock file. No key prefix and no tags, as
/// in Laravel.
/// </summary>
public sealed class FileStore : ICacheStoreWithAdd, ILockProvider, ICounterStore
{
    private const long Forever = 9999999999;
    private readonly TimeProvider _time;

    /// <param name="directory">Where entries live (Laravel's <c>path</c>).</param>
    /// <param name="lockDirectory">Where lock entries live (Laravel's <c>lock_path</c>); <paramref name="directory"/> when null.</param>
    /// <param name="time">The clock for expirations.</param>
    /// <param name="filePermission">Unix permissions for new entries (Laravel's <c>permission</c>), or null for the umask default.</param>
    public FileStore(string directory, string? lockDirectory = null, TimeProvider? time = null, UnixFileMode? filePermission = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Directory = directory;
        LockDirectory = lockDirectory;
        FilePermission = filePermission;
        _time = time ?? TimeProvider.System;
    }

    public string Directory { get; }

    public string? LockDirectory { get; }

    public UnixFileMode? FilePermission { get; }

    public string Prefix => string.Empty;

    /// <summary>The file for <paramref name="key"/> (Laravel's <c>path()</c>).</summary>
    public string PathFor(string key)
    {
        var hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Directory, hash[..2], hash[2..4], hash);
    }

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken ct = default)
        => (await ReadAsync(key, ct).ConfigureAwait(false)).Data;

    public async ValueTask<byte[]?[]> ManyAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var values = new byte[]?[keys.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = await GetAsync(keys[i], ct).ConfigureAwait(false);
        return values;
    }

    public async ValueTask<bool> PutAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        await WriteAsync(PathFor(key), Expiration(seconds), value, ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> PutManyAsync(IReadOnlyList<KeyValuePair<string, byte[]>> values, int seconds, CancellationToken ct = default)
    {
        foreach (var (key, value) in values)
            await PutAsync(key, value, seconds, ct).ConfigureAwait(false);
        return values.Count > 0;
    }

    /// <summary>
    /// Stores the value when the entry is missing or expired. Waits for the entry's lock (Laravel gives up when the
    /// entry's own lock is held; a lock shared by 1/256 of the keys must not make an unrelated add fail).
    /// </summary>
    public async ValueTask<bool> AddAsync(string key, byte[] value, int seconds, CancellationToken ct = default)
    {
        var path = PathFor(key);
        using var exclusive = await LockAsync(path, ct).ConfigureAwait(false);
        var expire = await ReadExpirationAsync(path, ct).ConfigureAwait(false);
        if (expire is { } existing && CurrentTime < existing)
            return false;
        await WriteAsync(path, Expiration(seconds), value, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Laravel's file increment: the stored value cast like PHP's <c>(int)</c> plus <paramref name="value"/>, keeping the
    /// remaining lifetime; a missing key starts at <paramref name="value"/> and never expires.
    /// </summary>
    public async ValueTask<long?> IncrementAsync(string key, long value = 1, CancellationToken ct = default)
    {
        var path = PathFor(key);
        using var exclusive = await LockAsync(path, ct).ConfigureAwait(false);
        var (data, expire) = await ReadAsync(key, ct).ConfigureAwait(false);
        var next = (data is null ? 0 : CacheSerializer.PhpIntegerCast(data)) + value;
        await WriteAsync(path, data is null ? Forever : expire!.Value, CacheSerializer.Integer(next), ct).ConfigureAwait(false);
        return next;
    }

    public ValueTask<long?> DecrementAsync(string key, long value = 1, CancellationToken ct = default) => IncrementAsync(key, -value, ct);

    /// <summary>Adds to a live counter keeping its expiry, or starts it expiring in <paramref name="seconds"/>, under the entry's lock.</summary>
    public async ValueTask<long> IncrementOrCreateAsync(string key, long amount, int seconds, CancellationToken ct = default)
    {
        var path = PathFor(key);
        using var exclusive = await LockAsync(path, ct).ConfigureAwait(false);
        var (data, expire) = await ReadAsync(key, ct).ConfigureAwait(false);
        if (data is null)
        {
            await WriteAsync(path, Expiration(seconds), CacheSerializer.Integer(amount), ct).ConfigureAwait(false);
            return amount;
        }
        var next = CacheSerializer.PhpIntegerCast(data) + amount;
        await WriteAsync(path, next == amount ? Expiration(seconds) : expire!.Value, CacheSerializer.Integer(next), ct).ConfigureAwait(false);
        return next;
    }

    /// <summary>Adds to a live counter, keeping its expiry, under the entry's lock; null when it is missing or expired.</summary>
    public async ValueTask<long?> IncrementIfLiveAsync(string key, long amount, CancellationToken ct = default)
    {
        var path = PathFor(key);
        using var exclusive = await LockAsync(path, ct).ConfigureAwait(false);
        var (data, expire) = await ReadAsync(key, ct).ConfigureAwait(false);
        if (data is null)
            return null;
        var next = CacheSerializer.PhpIntegerCast(data) + amount;
        await WriteAsync(path, expire!.Value, CacheSerializer.Integer(next), ct).ConfigureAwait(false);
        return next;
    }

    public ValueTask<bool> ForeverAsync(string key, byte[] value, CancellationToken ct = default) => PutAsync(key, value, 0, ct);

    /// <summary>Deletes the entry and, as Laravel does, its flexible timestamp.</summary>
    /// <remarks>
    /// Takes the entry's stripe lock, as <c>increment</c> and the rate-limiter counter do, so a forget that races a
    /// counter update is never undone by the update writing back the old count.
    /// </remarks>
    public async ValueTask<bool> ForgetAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        if (!File.Exists(path))
            return false;
        using (await LockAsync(path, ct).ConfigureAwait(false))
        {
            if (!DeleteEntry(path))
                return false;
        }
        var created = PathFor(CacheRepository.FlexibleCreatedPrefix + key);
        if (File.Exists(created))
        {
            using (await LockAsync(created, ct).ConfigureAwait(false))
                DeleteEntry(created);
        }
        return true;
    }

    /// <summary>Deletes one entry file; the caller holds its stripe lock.</summary>
    private static bool DeleteEntry(string path)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Deletes every entry directory. False when the directory does not exist or cannot be emptied.</summary>
    /// <summary>
    /// Deletes every entry, one stripe at a time under that stripe's lock, so a flush that races a counter update is
    /// never undone by the update writing back the old count. The 256 stripe lock files stay, so a process waiting
    /// on one never ends up holding a deleted file while another locks its replacement.
    /// </summary>
    public async ValueTask<bool> FlushAsync(CancellationToken ct = default)
    {
        if (!System.IO.Directory.Exists(Directory))
            return false;
        foreach (var stripe in System.IO.Directory.GetDirectories(Directory))
        {
            var lockPath = Path.Combine(stripe, ".lock");
            // LockAsync takes an entry path two levels below the stripe; any name in the stripe will do.
            using var exclusive = await LockAsync(Path.Combine(stripe, "00", "flush"), ct).ConfigureAwait(false);
            try
            {
                foreach (var file in System.IO.Directory.GetFiles(stripe, "*", SearchOption.AllDirectories))
                {
                    if (!string.Equals(file, lockPath, StringComparison.Ordinal))
                        File.Delete(file);
                }
                foreach (var directory in System.IO.Directory.GetDirectories(stripe))
                    System.IO.Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        return true;
    }

    public AtomicLock Lock(string name, int seconds = 0, string? owner = null)
    {
        var store = new FileStore(LockDirectory ?? Directory, null, _time, FilePermission);
        return new FileLock(store, "file-store-lock:" + name, seconds, owner, _time);
    }

    public AtomicLock RestoreLock(string name, string owner) => Lock(name, 0, owner);

    /// <summary>Extends a lock entry still held by <paramref name="expectedOwner"/>. Laravel's <c>refreshIfOwned</c>.</summary>
    public async ValueTask<bool> RefreshIfOwnedAsync(string key, string expectedOwner, int seconds, CancellationToken ct = default)
    {
        var path = PathFor(key);
        using var exclusive = await LockAsync(path, ct).ConfigureAwait(false);
        var (data, expire) = await ReadAsync(key, ct, deleteExpired: false).ConfigureAwait(false);
        if (data is null || expire is null || CurrentTime >= expire)
            return false;
        if (CacheSerializer.Default.Deserialize<string>(data) != expectedOwner)
            return false;
        await WriteAsync(path, Expiration(seconds), data, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Deletes a lock entry only while <paramref name="owner"/> holds it, under the entry's lock.</summary>
    public async ValueTask<bool> ForgetIfOwnedAsync(string key, string owner, CancellationToken ct = default)
    {
        var path = PathFor(key);
        using var exclusive = await LockAsync(path, ct).ConfigureAwait(false);
        var (data, _) = await ReadAsync(key, ct, deleteExpired: false).ConfigureAwait(false);
        if (data is null || CacheSerializer.Default.Deserialize<string>(data) != owner)
            return false;
        File.Delete(path);
        return true;
    }

    /// <summary>
    /// Deletes an expired entry, under the entry's lock and after reading it again, so a reader that saw the old
    /// entry never deletes one an atomic add has just written in its place.
    /// </summary>
    private async ValueTask ForgetIfExpiredAsync(string key, CancellationToken ct)
    {
        var path = PathFor(key);
        using var exclusive = TryLock(path);
        if (exclusive is null)
            return;
        if (await ReadExpirationAsync(path, ct).ConfigureAwait(false) is { } expire && CurrentTime >= expire)
        {
            // This stripe is held here, so delete directly; the flexible timestamp is best effort, as before.
            DeleteEntry(path);
            DeleteEntry(PathFor(CacheRepository.FlexibleCreatedPrefix + key));
        }
    }

    private long CurrentTime => _time.GetUtcNow().ToUnixTimeSeconds();

    private long Expiration(int seconds)
    {
        var time = CurrentTime + seconds;
        return seconds == 0 || time > Forever ? Forever : time;
    }

    private async ValueTask<(byte[]? Data, long? Expire)> ReadAsync(string key, CancellationToken ct, bool deleteExpired = true)
    {
        var path = PathFor(key);
        byte[] contents;
        try
        {
            contents = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }

        if (contents.Length < 10 || !Utf8Parser.TryParse(contents.AsSpan(0, 10), out long expire, out var consumed) || consumed != 10)
            return (null, null); // Unreadable: a miss. Not deleted, unlike Laravel: it may be a lock entry being replaced.
        if (CurrentTime >= expire)
        {
            if (deleteExpired)
                await ForgetIfExpiredAsync(key, ct).ConfigureAwait(false);
            return (null, null);
        }
        return (contents[10..], expire);
    }

    private static async ValueTask<long?> ReadExpirationAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[10];
            var read = await stream.ReadAtLeastAsync(buffer, 10, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            return read == 10 && Utf8Parser.TryParse(buffer, out long expire, out var consumed) && consumed == 10 ? expire : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async ValueTask WriteAsync(string path, long expiration, byte[] value, CancellationToken ct)
    {
        EnsureDirectory(path);
        var temporary = path + "." + AtomicLock.RandomOwner(8) + ".tmp";
        var header = Encoding.ASCII.GetBytes(expiration.ToString("D10", System.Globalization.CultureInfo.InvariantCulture));
        await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(value, ct).ConfigureAwait(false);
        }
        if (FilePermission is { } mode && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, mode);
        File.Move(temporary, path, overwrite: true);
    }

    private void EnsureDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (!System.IO.Directory.Exists(directory))
            System.IO.Directory.CreateDirectory(directory);
    }

    /// <summary>The entry's lock file: one of 256, shared by the entries whose hash starts with the same two digits.</summary>
    private static string LockPathFor(string path) => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path)!)!, ".lock");

    /// <summary>The entry's exclusive lock, or null when another holder has it (Laravel's non-blocking <c>flock</c>).</summary>
    private FileStream? TryLock(string path)
    {
        var lockPath = LockPathFor(path);
        EnsureDirectory(lockPath);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private async ValueTask<FileStream> LockAsync(string path, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            if (TryLock(path) is { } exclusive)
                return exclusive;
            if (_time.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                throw new LockTimeoutException($"The cache file {path} stayed locked for 10 seconds.");
            await Task.Delay(TimeSpan.FromMilliseconds(5), ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Laravel's <c>FileLock</c>: a lock entry in the lock directory, taken with the file store's atomic add.</summary>
public sealed class FileLock : StoreLock
{
    private readonly FileStore _files;

    public FileLock(FileStore store, string name, int seconds, string? owner = null, TimeProvider? time = null)
        : base(store, name, seconds, owner, time)
    {
        _files = store;
    }

    public override ValueTask<bool> AcquireAsync(CancellationToken ct = default)
        => _files.AddAsync(Name, CacheSerializer.Default.Serialize(Owner), Seconds, ct);

    public override ValueTask<bool> RefreshAsync(int? seconds = null, CancellationToken ct = default)
        => _files.RefreshIfOwnedAsync(Name, Owner, seconds ?? Seconds, ct);

    /// <summary>Checks the owner and deletes under the entry's lock, so an expired holder cannot delete its successor's lock.</summary>
    public override ValueTask<bool> ReleaseAsync(CancellationToken ct = default) => _files.ForgetIfOwnedAsync(Name, Owner, ct);
}
