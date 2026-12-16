using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

/// <summary>
/// A named storage disk, matching Laravel 12's <c>Illuminate\Filesystem\FilesystemAdapter</c>.
/// </summary>
public interface IStorageDisk
{
    DiskOptions Options { get; }

    bool ThrowsExceptions => Options.Throw;

    bool ProvidesTemporaryUrls { get; }

    // Existence
    Task<bool> ExistsAsync(string path, CancellationToken ct = default);
    Task<bool> MissingAsync(string path, CancellationToken ct = default);
    Task<bool> FileExistsAsync(string path, CancellationToken ct = default);
    Task<bool> FileMissingAsync(string path, CancellationToken ct = default);
    Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default);
    Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default);

    // Path & read
    string Path(string path);
    Task<byte[]?> GetAsync(string path, CancellationToken ct = default);
    Task<string?> GetStringAsync(string path, CancellationToken ct = default);
    Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default);
    Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default);
    Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default);
    Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default);

    // HTTP responses
    Task<Response> ResponseAsync(
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string disposition = "inline",
        CancellationToken ct = default);

    Task<Response> DownloadAsync(
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default);

    Task<Response> ServeAsync(
        Request request,
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default);

    // Write
    Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default);

    /// <summary>Laravel's <c>put($path, UploadedFile)</c>: stores the upload under a hash name in <paramref name="path"/> and returns its path.</summary>
    Task<string?> PutAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFileAsync(path, file, options, ct);

    /// <summary>Laravel's <c>put($path, UploadedFile)</c> for a validated upload.</summary>
    Task<string?> PutAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFileAsync(path, file, options, ct);

    /// <summary>Laravel's <c>put($path, File)</c>: stores the file under a hash name in <paramref name="path"/> and returns its path.</summary>
    Task<string?> PutAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFileAsync(path, file, options, ct);

    Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default);
    Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default);

    Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default);
    Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default);

    // Mutate
    Task<bool> DeleteAsync(string path, CancellationToken ct = default);
    Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default);
    Task<bool> CopyAsync(string from, string to, CancellationToken ct = default);
    Task<bool> MoveAsync(string from, string to, CancellationToken ct = default);

    // Visibility
    Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default);
    Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default);

    // Metadata
    Task<long> SizeAsync(string path, CancellationToken ct = default);
    Task<long> LastModifiedAsync(string path, CancellationToken ct = default);
    Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default);
    Task<string?> MimeTypeAsync(string path, CancellationToken ct = default);
    Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default);

    // URLs
    string Url(string path);
    string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null);
    TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null);
    void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback);

    /// <summary>Laravel's <c>buildTemporaryUploadUrlsUsing</c>: a callback that creates temporary upload URLs for this disk.</summary>
    void BuildTemporaryUploadUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl> callback)
        => throw new NotSupportedException("This driver does not support temporary upload URL callbacks.");

    // Listings & directories
    Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default);
    Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default);
    Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default);
    Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default);
    Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default);
    Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default);
}
