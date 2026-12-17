using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Storage.S3;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Storage;

/// <summary>
/// Default implementation of <see cref="IStorageManager"/> (Laravel's <c>FilesystemManager</c>).
/// Caches resolved disks by name and forwards default-disk calls.
/// </summary>
public sealed class StorageManager : IStorageManager, IDisposable
{
    private readonly StorageOptions _options;
    private readonly IServiceProvider _services;
    private readonly ConcurrentDictionary<string, Lazy<IStorageDisk>> _disks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IStorageDisk>> _overrides = new(StringComparer.Ordinal);
    // Disks the manager built (and so disposes on purge, forget, replacement and dispose); a disk passed to Set is the caller's.
    private readonly HashSet<IStorageDisk> _owned = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();

    public StorageManager(StorageOptions options, IServiceProvider services)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        DefaultDisk = options.Default;
        DefaultCloudDisk = options.DefaultCloud;
    }

    public string DefaultDisk { get; set; }

    public string DefaultCloudDisk { get; set; }

    public IStorageDisk Disk(string? name = null)
    {
        var diskName = string.IsNullOrEmpty(name) ? DefaultDisk : name;
        lock (_gate)
        {
            if (_overrides.TryGetValue(diskName, out var stack) && stack.Count > 0)
                return stack[^1];
        }
        var lazy = _disks.GetOrAdd(diskName, n => new Lazy<IStorageDisk>(() => ResolveDisk(n), LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return lazy.Value;
        }
        catch
        {
            // A disk that failed to build is not cached: the next call tries again.
            _disks.TryRemove(new KeyValuePair<string, Lazy<IStorageDisk>>(diskName, lazy));
            throw;
        }
    }

    /// <summary>Builds a disk from configuration (Laravel's <c>Storage::build</c>); the caller owns and disposes it.</summary>
    public IStorageDisk Build(DiskOptions config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config is LocalDiskOptions { Serve: true })
        {
            throw new InvalidOperationException(
                "On-demand disks created with Build() cannot be served by the built-in storage handler (Serve = true). " +
                "Register the disk in AddStorage(...) or use BuildTemporaryUrlsUsing(...).");
        }
        return CreateDisk("ondemand", config, registered: false);
    }

    public IStorageManager Set(string name, IStorageDisk disk)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(disk);
        IStorageDisk? previous = null;
        _disks.AddOrUpdate(name,
            _ => new Lazy<IStorageDisk>(disk),
            (_, old) =>
            {
                previous = old.IsValueCreated ? old.Value : null;
                return new Lazy<IStorageDisk>(disk);
            });
        if (previous is not null && !ReferenceEquals(previous, disk))
            DisposeIfOwned(previous);
        return this;
    }

    public IStorageManager ForgetDisk(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_disks.TryRemove(name, out var removed) && removed.IsValueCreated)
            DisposeIfOwned(removed.Value);
        return this;
    }

    public IStorageManager ForgetDisk(IEnumerable<string> names)
    {
        foreach (var name in names)
            ForgetDisk(name);
        return this;
    }

    public void Purge(string? name = null)
    {
        ForgetDisk(string.IsNullOrEmpty(name) ? DefaultDisk : name);
    }

    private void DisposeIfOwned(IStorageDisk disk)
    {
        bool owned;
        lock (_gate)
            owned = _owned.Remove(disk);
        if (owned && disk is IDisposable disposable)
            disposable.Dispose();
    }

    /// <summary>
    /// Test fake seam (LaraNet.Testing's StorageFake): pushes <paramref name="fake"/> over <paramref name="name"/>. Fakes
    /// stack; <see cref="RemoveFake"/> removes exactly the given fake, so disposing fakes out of order never exposes the
    /// real disk while a later fake is live, and never brings back a fake that was already removed.
    /// </summary>
    internal void InstallFake(string name, IStorageDisk fake)
    {
        lock (_gate)
        {
            if (!_overrides.TryGetValue(name, out var stack))
                _overrides[name] = stack = [];
            stack.Add(fake);
        }
    }

    /// <summary>The live fake on top of <paramref name="name"/>'s stack, or null.</summary>
    internal IStorageDisk? CurrentFake(string name)
    {
        lock (_gate)
            return _overrides.TryGetValue(name, out var stack) && stack.Count > 0 ? stack[^1] : null;
    }

    internal void RemoveFake(string name, IStorageDisk fake)
    {
        lock (_gate)
        {
            if (!_overrides.TryGetValue(name, out var stack))
                return;
            var index = stack.FindLastIndex(d => ReferenceEquals(d, fake));
            if (index >= 0)
                stack.RemoveAt(index);
            if (stack.Count == 0)
                _overrides.Remove(name);
        }
    }

    internal StorageOptions StorageOptions => _options;

    /// <summary>The configured disk options for <paramref name="name"/>, or null.</summary>
    internal DiskOptions? ConfigFor(string name) => _options.Disks.TryGetValue(name, out var config) ? config : null;

    /// <summary>The innermost disk below read-only wrappers.</summary>
    internal static IStorageDisk Unwrap(IStorageDisk disk)
    {
        while (disk is ReadOnlyDisk readOnly)
            disk = readOnly.Inner;
        return disk;
    }

    private IStorageDisk ResolveDisk(string name)
    {
        if (!_options.Disks.TryGetValue(name, out var config))
            throw new InvalidOperationException($"Storage disk [{name}] does not have a configured driver.");
        var disk = CreateDisk(name, config, registered: true);
        lock (_gate)
            _owned.Add(disk);
        return disk;
    }

    /// <summary>
    /// Builds a disk. A local disk gets its served-disk entry only when <paramref name="registered"/> and
    /// <c>AddStorage</c> froze one for this name and this exact options instance: a disk added or replaced later, or
    /// built on demand, cannot sign storage URLs.
    /// </summary>
    private IStorageDisk CreateDisk(string name, DiskOptions config, bool registered)
    {
        IStorageDisk disk;
        var prefix = config is ScopedDiskOptions ? null : PathNormalizer.Normalize(config.Prefix, allowEmpty: true);
        if (_options.CustomDrivers.TryGetValue(config.Driver, out var customFactory))
        {
            disk = customFactory(_services, config);
            if (!string.IsNullOrEmpty(prefix))
                disk = new PrefixedDisk(disk, prefix, config, ownsInner: true);
        }
        else
        {
            var logger = _services.GetService<ILoggerFactory>()?.CreateLogger($"LaraNet.Storage.{name}");
            var time = _services.GetService<TimeProvider>();
            switch (config)
            {
                case LocalDiskOptions local:
                {
                    var registration = registered ? _services.GetService<StorageServeRegistry>()?.Find(name, local) : null;
                    var created = new LocalDisk(name, local, _services.GetService<UrlSigner>(), logger, time, registration);
                    if (string.IsNullOrEmpty(prefix))
                    {
                        disk = created;
                    }
                    else
                    {
                        using (created)
                            disk = created.CreateScope(name, prefix, null, signAsSelf: true);
                    }
                    break;
                }
                case S3DiskOptions s3:
                {
                    var created = new S3Disk(name, s3, logger: logger, time: time);
                    // A prefixed S3 disk is a scope over the created one, which hands its client over.
                    disk = string.IsNullOrEmpty(prefix) ? created : created.CreateScope(name, prefix, null, ownsClient: true);
                    break;
                }
                case ScopedDiskOptions scoped:
                    disk = new ScopedDisk(this, name, scoped);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported storage driver [{config.Driver}] for disk [{name}].");
            }
        }

        if (config.ReadOnly && config is not ScopedDiskOptions)
            disk = new ReadOnlyDisk(disk, ownsInner: true);

        return disk;
    }

    public void Dispose()
    {
        List<IStorageDisk> owned;
        lock (_gate)
        {
            owned = [.. _owned];
            _owned.Clear();
        }
        foreach (var disk in owned)
        {
            if (disk is IDisposable d)
                d.Dispose();
        }
        _disks.Clear();
    }

    // Forward all IStorageDisk methods to Disk(null) (the default disk).
    public DiskOptions Options => Disk().Options;
    public bool ProvidesTemporaryUrls => Disk().ProvidesTemporaryUrls;

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => Disk().ExistsAsync(path, ct);
    public Task<bool> MissingAsync(string path, CancellationToken ct = default) => Disk().MissingAsync(path, ct);
    public Task<bool> FileExistsAsync(string path, CancellationToken ct = default) => Disk().FileExistsAsync(path, ct);
    public Task<bool> FileMissingAsync(string path, CancellationToken ct = default) => Disk().FileMissingAsync(path, ct);
    public Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default) => Disk().DirectoryExistsAsync(path, ct);
    public Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default) => Disk().DirectoryMissingAsync(path, ct);
    public string Path(string path) => Disk().Path(path);
    public Task<byte[]?> GetAsync(string path, CancellationToken ct = default) => Disk().GetAsync(path, ct);
    public Task<string?> GetStringAsync(string path, CancellationToken ct = default) => Disk().GetStringAsync(path, ct);
    public Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default) => Disk().JsonAsync(path, jsonTypeInfo, ct);
    public Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default) => Disk().JsonAsync(path, ct);
    public Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default) => Disk().ReadStreamAsync(path, ct);
    public Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default) => Disk().ReadAndDeleteAsync(path, ct);
    public Task<Response> ResponseAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, string disposition = "inline", CancellationToken ct = default)
        => Disk().ResponseAsync(path, name, headers, disposition, ct);
    public Task<Response> DownloadAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => Disk().DownloadAsync(path, name, headers, ct);
    public Task<Response> ServeAsync(Request request, string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => Disk().ServeAsync(request, path, name, headers, ct);
    public Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutAsync(path, contents, options, ct);
    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutAsync(path, contents, options, ct);
    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutAsync(path, contents, options, ct);
    public Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().WriteStreamAsync(path, stream, options, ct);
    public Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutFileAsAsync(path, file, name, options, ct);
    public Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutFileAsAsync(path, file, name, options, ct);
    public Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Disk().PutFileAsAsync(path, file, name, options, ct);
    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => Disk().PrependAsync(path, data, separator, ct);
    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => Disk().AppendAsync(path, data, separator, ct);
    public Task<bool> DeleteAsync(string path, CancellationToken ct = default) => Disk().DeleteAsync(path, ct);
    public Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default) => Disk().DeleteAsync(paths, ct);
    public Task<bool> CopyAsync(string from, string to, CancellationToken ct = default) => Disk().CopyAsync(from, to, ct);
    public Task<bool> MoveAsync(string from, string to, CancellationToken ct = default) => Disk().MoveAsync(from, to, ct);
    public Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default) => Disk().GetVisibilityAsync(path, ct);
    public Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default) => Disk().SetVisibilityAsync(path, visibility, ct);
    public Task<long> SizeAsync(string path, CancellationToken ct = default) => Disk().SizeAsync(path, ct);
    public Task<long> LastModifiedAsync(string path, CancellationToken ct = default) => Disk().LastModifiedAsync(path, ct);
    public Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default) => Disk().LastModifiedUtcAsync(path, ct);
    public Task<string?> MimeTypeAsync(string path, CancellationToken ct = default) => Disk().MimeTypeAsync(path, ct);
    public Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default) => Disk().ChecksumAsync(path, algorithm, ct);
    public string Url(string path) => Disk().Url(path);
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => Disk().TemporaryUrl(path, expiration, options);
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => Disk().TemporaryUploadUrl(path, expiration, options);
    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback) => Disk().BuildTemporaryUrlsUsing(callback);
    public Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => Disk().FilesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default) => Disk().AllFilesAsync(directory, ct);
    public Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => Disk().DirectoriesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default) => Disk().AllDirectoriesAsync(directory, ct);
    public Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default) => Disk().MakeDirectoryAsync(path, ct);
    public Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default) => Disk().DeleteDirectoryAsync(directory, ct);
}
