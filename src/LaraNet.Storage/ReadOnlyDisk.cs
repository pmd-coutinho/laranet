using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

/// <summary>
/// Wraps any <see cref="IStorageDisk"/> to block all mutating operations (Laravel's <c>read-only</c> option /
/// Flysystem's <c>ReadOnlyFilesystemAdapter</c>).
/// </summary>
public sealed class ReadOnlyDisk : IStorageDisk, IDisposable
{
    private readonly IStorageDisk _inner;
    private readonly bool _ownsInner;

    /// <summary>Wraps <paramref name="inner"/>; <paramref name="ownsInner"/> makes <see cref="Dispose"/> dispose it too.</summary>
    public ReadOnlyDisk(IStorageDisk inner, bool ownsInner = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ownsInner = ownsInner;
    }

    /// <summary>The wrapped disk.</summary>
    public IStorageDisk Inner => _inner;

    public void Dispose()
    {
        if (_ownsInner && _inner is IDisposable disposable)
            disposable.Dispose();
    }

    public DiskOptions Options => _inner.Options;

    public bool ProvidesTemporaryUrls => _inner.ProvidesTemporaryUrls;

    private T Deny<T>(string operation, T fallback)
    {
        if (Options.Throw)
            throw new StorageReadOnlyException($"Cannot perform '{operation}' on a read-only storage disk.");
        return fallback;
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => _inner.ExistsAsync(path, ct);
    public Task<bool> MissingAsync(string path, CancellationToken ct = default) => _inner.MissingAsync(path, ct);
    public Task<bool> FileExistsAsync(string path, CancellationToken ct = default) => _inner.FileExistsAsync(path, ct);
    public Task<bool> FileMissingAsync(string path, CancellationToken ct = default) => _inner.FileMissingAsync(path, ct);
    public Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default) => _inner.DirectoryExistsAsync(path, ct);
    public Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default) => _inner.DirectoryMissingAsync(path, ct);

    public string Path(string path) => _inner.Path(path);
    public Task<byte[]?> GetAsync(string path, CancellationToken ct = default) => _inner.GetAsync(path, ct);
    public Task<string?> GetStringAsync(string path, CancellationToken ct = default) => _inner.GetStringAsync(path, ct);
    public Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default) => _inner.JsonAsync(path, jsonTypeInfo, ct);
    public Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default) => _inner.JsonAsync(path, ct);
    public Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default) => _inner.ReadStreamAsync(path, ct);
    public Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default) => Task.FromResult(Deny<byte[]?>("readAndDelete", null));

    public Task<Response> ResponseAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, string disposition = "inline", CancellationToken ct = default)
        => _inner.ResponseAsync(path, name, headers, disposition, ct);
    public Task<Response> DownloadAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => _inner.DownloadAsync(path, name, headers, ct);
    public Task<Response> ServeAsync(Request request, string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => _inner.ServeAsync(request, path, name, headers, ct);

    public Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny("put", false));
    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny("put", false));
    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny("put", false));
    public Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny("writeStream", false));

    public Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny<string?>("putFile", null));
    public Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny<string?>("putFile", null));
    public Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny<string?>("putFile", null));
    public Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny<string?>("putFileAs", null));
    public Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny<string?>("putFileAs", null));
    public Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => Task.FromResult(Deny<string?>("putFileAs", null));

    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => Task.FromResult(Deny("prepend", false));
    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => Task.FromResult(Deny("append", false));

    public Task<bool> DeleteAsync(string path, CancellationToken ct = default) => Task.FromResult(Deny("delete", false));
    public Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default) => Task.FromResult(Deny("delete", false));
    public Task<bool> CopyAsync(string from, string to, CancellationToken ct = default) => Task.FromResult(Deny("copy", false));
    public Task<bool> MoveAsync(string from, string to, CancellationToken ct = default) => Task.FromResult(Deny("move", false));

    public Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default) => _inner.GetVisibilityAsync(path, ct);
    public Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default) => Task.FromResult(Deny("setVisibility", false));

    public Task<long> SizeAsync(string path, CancellationToken ct = default) => _inner.SizeAsync(path, ct);
    public Task<long> LastModifiedAsync(string path, CancellationToken ct = default) => _inner.LastModifiedAsync(path, ct);
    public Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default) => _inner.LastModifiedUtcAsync(path, ct);
    public Task<string?> MimeTypeAsync(string path, CancellationToken ct = default) => _inner.MimeTypeAsync(path, ct);
    public Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default) => _inner.ChecksumAsync(path, algorithm, ct);

    public string Url(string path) => _inner.Url(path);
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => _inner.TemporaryUrl(path, expiration, options);
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null)
        => throw new StorageReadOnlyException("Cannot create a temporary upload URL on a read-only storage disk.");
    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback) => _inner.BuildTemporaryUrlsUsing(callback);

    public Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => _inner.FilesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default) => _inner.AllFilesAsync(directory, ct);
    public Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => _inner.DirectoriesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default) => _inner.AllDirectoriesAsync(directory, ct);
    public Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default) => Task.FromResult(Deny("makeDirectory", false));
    public Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default) => Task.FromResult(Deny("deleteDirectory", false));
}
