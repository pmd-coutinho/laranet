using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

/// <summary>
/// Wraps a disk of a custom driver with a mandatory path prefix (Laravel's <c>PathPrefixedAdapter</c>). Local and S3
/// disks are scoped natively instead (their own directory handle or key root); see <see cref="ScopedDisk"/>.
/// </summary>
internal sealed class PrefixedDisk : IStorageDisk, IDisposable
{
    private readonly IStorageDisk _inner;
    private readonly string _prefix;
    private readonly DiskOptions _options;
    private readonly StorageVisibility? _visibilityOverride;

    private readonly bool _ownsInner;

    public PrefixedDisk(IStorageDisk inner, string prefix, DiskOptions options, StorageVisibility? visibilityOverride = null, bool ownsInner = false)
    {
        _ownsInner = ownsInner;
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _prefix = PathNormalizer.Normalize(prefix, allowEmpty: true);
        if (_prefix.Length == 0)
            throw new InvalidOperationException("A prefixed disk needs a non-empty prefix.");
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _visibilityOverride = visibilityOverride;
    }

    public DiskOptions Options => _options;

    internal IStorageDisk Inner => _inner;

    public void Dispose()
    {
        if (_ownsInner && _inner is IDisposable disposable)
            disposable.Dispose();
    }

    public bool ProvidesTemporaryUrls => _inner.ProvidesTemporaryUrls;

    private string Scope(string? path, bool allowEmpty = false)
    {
        var normalized = PathNormalizer.Normalize(path, allowEmpty);
        return PathNormalizer.Join(_prefix, normalized);
    }

    private string Unscope(string fullPath)
    {
        if (_prefix.Length == 0)
            return fullPath;
        var withSlash = _prefix + "/";
        return fullPath.StartsWith(withSlash, StringComparison.Ordinal)
            ? fullPath[withSlash.Length..]
            : fullPath;
    }

    private StorageWriteOptions? MergeVisibility(StorageWriteOptions? options)
    {
        if (_visibilityOverride is null)
            return options;
        if (options is null)
            return new StorageWriteOptions { Visibility = _visibilityOverride };
        if (options.Visibility is not null)
            return options;
        return new StorageWriteOptions
        {
            Visibility = _visibilityOverride,
            DirectoryVisibility = options.DirectoryVisibility,
            ContentType = options.ContentType,
            Headers = options.Headers,
        };
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => _inner.ExistsAsync(Scope(path, true), ct);
    public Task<bool> MissingAsync(string path, CancellationToken ct = default) => _inner.MissingAsync(Scope(path, true), ct);
    public Task<bool> FileExistsAsync(string path, CancellationToken ct = default) => _inner.FileExistsAsync(Scope(path), ct);
    public Task<bool> FileMissingAsync(string path, CancellationToken ct = default) => _inner.FileMissingAsync(Scope(path), ct);
    public Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default) => _inner.DirectoryExistsAsync(Scope(path, true), ct);
    public Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default) => _inner.DirectoryMissingAsync(Scope(path, true), ct);

    public string Path(string path) => _inner.Path(Scope(path, true));
    public Task<byte[]?> GetAsync(string path, CancellationToken ct = default) => _inner.GetAsync(Scope(path), ct);
    public Task<string?> GetStringAsync(string path, CancellationToken ct = default) => _inner.GetStringAsync(Scope(path), ct);
    public Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default) => _inner.JsonAsync(Scope(path), jsonTypeInfo, ct);
    public Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default) => _inner.JsonAsync(Scope(path), ct);
    public Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default) => _inner.ReadStreamAsync(Scope(path), ct);
    public Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default) => _inner.ReadAndDeleteAsync(Scope(path), ct);

    public Task<Response> ResponseAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, string disposition = "inline", CancellationToken ct = default)
        => _inner.ResponseAsync(Scope(path), name, headers, disposition, ct);

    public Task<Response> DownloadAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => _inner.DownloadAsync(Scope(path), name, headers, ct);

    public Task<Response> ServeAsync(Request request, string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => _inner.ServeAsync(request, Scope(path), name, headers, ct);

    public Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => _inner.PutAsync(Scope(path), contents, MergeVisibility(options), ct);

    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => _inner.PutAsync(Scope(path), contents, MergeVisibility(options), ct);

    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => _inner.PutAsync(Scope(path), contents, MergeVisibility(options), ct);

    public Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default)
        => _inner.WriteStreamAsync(Scope(path), stream, MergeVisibility(options), ct);

    public async Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => await _inner.PutFileAsync(Scope(path, true), file, MergeVisibility(options), ct).ConfigureAwait(false) is { } stored ? Unscope(stored) : null;

    public async Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => await _inner.PutFileAsync(Scope(path, true), file, MergeVisibility(options), ct).ConfigureAwait(false) is { } stored ? Unscope(stored) : null;

    public async Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => await _inner.PutFileAsync(Scope(path, true), file, MergeVisibility(options), ct).ConfigureAwait(false) is { } stored ? Unscope(stored) : null;

    public async Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default)
        => await _inner.PutFileAsAsync(Scope(path, true), file, name, MergeVisibility(options), ct).ConfigureAwait(false) is { } stored ? Unscope(stored) : null;

    public async Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default)
        => await _inner.PutFileAsAsync(Scope(path, true), file, name, MergeVisibility(options), ct).ConfigureAwait(false) is { } stored ? Unscope(stored) : null;

    public async Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default)
        => await _inner.PutFileAsAsync(Scope(path, true), file, name, MergeVisibility(options), ct).ConfigureAwait(false) is { } stored ? Unscope(stored) : null;

    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default)
        => _inner.PrependAsync(Scope(path), data, separator, ct);

    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default)
        => _inner.AppendAsync(Scope(path), data, separator, ct);

    public Task<bool> DeleteAsync(string path, CancellationToken ct = default) => _inner.DeleteAsync(Scope(path), ct);
    public Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default) => _inner.DeleteAsync(paths.Select(p => Scope(p)), ct);
    public Task<bool> CopyAsync(string from, string to, CancellationToken ct = default) => _inner.CopyAsync(Scope(from), Scope(to), ct);
    public Task<bool> MoveAsync(string from, string to, CancellationToken ct = default) => _inner.MoveAsync(Scope(from), Scope(to), ct);

    public Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default) => _inner.GetVisibilityAsync(Scope(path), ct);
    public Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default) => _inner.SetVisibilityAsync(Scope(path), visibility, ct);

    public Task<long> SizeAsync(string path, CancellationToken ct = default) => _inner.SizeAsync(Scope(path), ct);
    public Task<long> LastModifiedAsync(string path, CancellationToken ct = default) => _inner.LastModifiedAsync(Scope(path), ct);
    public Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default) => _inner.LastModifiedUtcAsync(Scope(path), ct);
    public Task<string?> MimeTypeAsync(string path, CancellationToken ct = default) => _inner.MimeTypeAsync(Scope(path), ct);
    public Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default) => _inner.ChecksumAsync(Scope(path), algorithm, ct);

    public string Url(string path) => _inner.Url(Scope(path, true));
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => _inner.TemporaryUrl(Scope(path), expiration, options);
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => _inner.TemporaryUploadUrl(Scope(path), expiration, options);
    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback) => _inner.BuildTemporaryUrlsUsing(callback);

    public async Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default)
        => (await _inner.FilesAsync(Scope(directory, true), recursive, ct).ConfigureAwait(false)).Select(Unscope).ToList();

    public async Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default)
        => (await _inner.AllFilesAsync(Scope(directory, true), ct).ConfigureAwait(false)).Select(Unscope).ToList();

    public async Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default)
        => (await _inner.DirectoriesAsync(Scope(directory, true), recursive, ct).ConfigureAwait(false)).Select(Unscope).ToList();

    public async Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default)
        => (await _inner.AllDirectoriesAsync(Scope(directory, true), ct).ConfigureAwait(false)).Select(Unscope).ToList();

    public Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default) => _inner.MakeDirectoryAsync(Scope(path, true), ct);
    public Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default) => _inner.DeleteDirectoryAsync(Scope(directory, true), ct);
}
