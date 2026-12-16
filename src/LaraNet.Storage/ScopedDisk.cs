using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using LaraNet.Storage.S3;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

/// <summary>
/// Laravel's <c>scoped</c> driver (<c>FilesystemManager::createScopedDriver</c>): a disk confined to a prefix of
/// another disk, inheriting the parent's settings except the scope's own visibility and throw. Every call resolves
/// the parent through the manager, so a scope follows its parent through <c>Storage::fake</c>, <c>set</c> and
/// <c>purge</c>. For each parent instance it derives a native disk: a local scope opens its own directory handle (no
/// link is followed, so a link inside the scope cannot reach a sibling), an S3 scope shares the client with a longer
/// key root, and other drivers get a prefix wrapper. Callbacks registered on a scope stay on the scope.
/// </summary>
public sealed class ScopedDisk : IStorageDisk, IDisposable
{
    private readonly StorageManager _manager;
    private readonly string _name;
    private readonly ScopedDiskOptions _options;
    private readonly string _prefix;
    private readonly object _gate = new();
    private IStorageDisk? _parent;
    private IStorageDisk? _derived;
    private Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string>? _temporaryUrlCallback;
    private Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl>? _temporaryUploadUrlCallback;

    internal ScopedDisk(StorageManager manager, string name, ScopedDiskOptions options)
    {
        _manager = manager;
        _name = name;
        _options = options;
        if (string.IsNullOrEmpty(options.Disk))
            throw new InvalidOperationException($"Scoped disk [{name}] is missing \"disk\" configuration option.");
        _prefix = PathNormalizer.Normalize(options.Prefix, allowEmpty: true);
        if (_prefix.Length == 0)
            throw new InvalidOperationException($"Scoped disk [{name}] is missing \"prefix\" configuration option.");
    }

    /// <summary>The disk this scope currently resolves to (derived from the parent the manager returns now).</summary>
    internal IStorageDisk Current
    {
        get
        {
            var parent = _manager.Disk(_options.Disk);
            lock (_gate)
            {
                if (_derived is not null && ReferenceEquals(parent, _parent))
                    return _derived;
                // A superseded derived disk is not disposed here: an operation may still be using it. Its handles are
                // released when it is collected (or when this scope is disposed, for the current one).
                var derived = Derive(parent);
                if (_temporaryUrlCallback is not null)
                    derived.BuildTemporaryUrlsUsing(_temporaryUrlCallback);
                if (_temporaryUploadUrlCallback is not null)
                    derived.BuildTemporaryUploadUrlsUsing(_temporaryUploadUrlCallback);
                (_parent, _derived) = (parent, derived);
                return derived;
            }
        }
    }

    private IStorageDisk Derive(IStorageDisk parent)
    {
        IStorageDisk derived = parent switch
        {
            ReadOnlyDisk readOnly => new ReadOnlyDisk(Derive(readOnly.Inner), ownsInner: true),
            ScopedDisk scope => Derive(scope.Current),
            LocalDisk local => local.CreateScope(_name, _prefix, _options, signAsSelf: false),
            S3Disk s3 => s3.CreateScope(_name, _prefix, _options),
            _ => new PrefixedDisk(parent, _prefix, parent.Options, _options.VisibilityIsSet ? _options.Visibility : null),
        };
        return _options.ReadOnly && derived is not ReadOnlyDisk ? new ReadOnlyDisk(derived, ownsInner: true) : derived;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_derived is IDisposable disposable)
                disposable.Dispose();
            (_parent, _derived) = (null, null);
        }
    }

    /// <summary>The effective settings: the parent's, with the scope's visibility and throw when it sets them.</summary>
    public DiskOptions Options => Current.Options;

    public bool ProvidesTemporaryUrls => Current.ProvidesTemporaryUrls;

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => Current.ExistsAsync(path, ct);
    public Task<bool> MissingAsync(string path, CancellationToken ct = default) => Current.MissingAsync(path, ct);
    public Task<bool> FileExistsAsync(string path, CancellationToken ct = default) => Current.FileExistsAsync(path, ct);
    public Task<bool> FileMissingAsync(string path, CancellationToken ct = default) => Current.FileMissingAsync(path, ct);
    public Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default) => Current.DirectoryExistsAsync(path, ct);
    public Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default) => Current.DirectoryMissingAsync(path, ct);
    public string Path(string path) => Current.Path(path);
    public Task<byte[]?> GetAsync(string path, CancellationToken ct = default) => Current.GetAsync(path, ct);
    public Task<string?> GetStringAsync(string path, CancellationToken ct = default) => Current.GetStringAsync(path, ct);
    public Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default) => Current.JsonAsync(path, jsonTypeInfo, ct);
    public Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default) => Current.JsonAsync(path, ct);
    public Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default) => Current.ReadStreamAsync(path, ct);
    public Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default) => Current.ReadAndDeleteAsync(path, ct);
    public Task<Response> ResponseAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, string disposition = "inline", CancellationToken ct = default)
        => Current.ResponseAsync(path, name, headers, disposition, ct);
    public Task<Response> DownloadAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => Current.DownloadAsync(path, name, headers, ct);
    public Task<Response> ServeAsync(Request request, string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => Current.ServeAsync(request, path, name, headers, ct);
    public Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutAsync(path, contents, options, ct);
    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutAsync(path, contents, options, ct);
    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutAsync(path, contents, options, ct);
    public Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.WriteStreamAsync(path, stream, options, ct);
    public Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutFileAsAsync(path, file, name, options, ct);
    public Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutFileAsAsync(path, file, name, options, ct);
    public Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Current.PutFileAsAsync(path, file, name, options, ct);
    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => Current.PrependAsync(path, data, separator, ct);
    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => Current.AppendAsync(path, data, separator, ct);
    public Task<bool> DeleteAsync(string path, CancellationToken ct = default) => Current.DeleteAsync(path, ct);
    public Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default) => Current.DeleteAsync(paths, ct);
    public Task<bool> CopyAsync(string from, string to, CancellationToken ct = default) => Current.CopyAsync(from, to, ct);
    public Task<bool> MoveAsync(string from, string to, CancellationToken ct = default) => Current.MoveAsync(from, to, ct);
    public Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default) => Current.GetVisibilityAsync(path, ct);
    public Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default) => Current.SetVisibilityAsync(path, visibility, ct);
    public Task<long> SizeAsync(string path, CancellationToken ct = default) => Current.SizeAsync(path, ct);
    public Task<long> LastModifiedAsync(string path, CancellationToken ct = default) => Current.LastModifiedAsync(path, ct);
    public Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default) => Current.LastModifiedUtcAsync(path, ct);
    public Task<string?> MimeTypeAsync(string path, CancellationToken ct = default) => Current.MimeTypeAsync(path, ct);
    public Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default) => Current.ChecksumAsync(path, algorithm, ct);
    public string Url(string path) => Current.Url(path);
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => Current.TemporaryUrl(path, expiration, options);
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => Current.TemporaryUploadUrl(path, expiration, options);

    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            _temporaryUrlCallback = callback;
            _derived?.BuildTemporaryUrlsUsing(callback);
        }
    }

    public void BuildTemporaryUploadUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            _temporaryUploadUrlCallback = callback;
            _derived?.BuildTemporaryUploadUrlsUsing(callback);
        }
    }

    public Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => Current.FilesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default) => Current.AllFilesAsync(directory, ct);
    public Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => Current.DirectoriesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default) => Current.AllDirectoriesAsync(directory, ct);
    public Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default) => Current.MakeDirectoryAsync(path, ct);
    public Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default) => Current.DeleteDirectoryAsync(directory, ct);
}
