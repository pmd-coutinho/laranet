using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;

namespace LaraNet.Storage;

/// <summary>
/// Laravel's <c>UploadedFile</c> storage helpers (<c>Store</c>, <c>StoreAs</c>, <c>StorePublicly</c>,
/// <c>StorePubliclyAs</c>, <c>HashName</c>) for <see cref="IFormFile"/> and <see cref="ValidationFile"/>. The random
/// stem of <c>HashName</c> is generated once per file object and reused by every store call, and the extension comes
/// from the content (none when the type is unknown), as in Laravel's <c>FileHelpers</c>.
/// </summary>
public static class UploadedFileExtensions
{
    public static string HashName(this IFormFile file, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StorageHelpers.HashName(file, path, StorageHelpers.GuessExtension(file));
    }

    public static string HashName(this ValidationFile file, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        return StorageHelpers.HashName(file, path, StorageHelpers.GuessExtension(file));
    }

    public static Task<string?> StoreAsync(this IFormFile file, IStorageManager storage, string path = "", string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsync(path, file, options, ct);

    public static Task<string?> StoreAsAsync(this IFormFile file, IStorageManager storage, string path, string name, string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsAsync(path, file, name, options, ct);

    /// <summary>Laravel's <c>storeAs($name)</c> with no directory: stores at the root of the default disk.</summary>
    public static Task<string?> StoreAsAsync(this IFormFile file, IStorageManager storage, string name)
        => storage.Disk().PutFileAsAsync(string.Empty, file, name);

    public static Task<string?> StorePubliclyAsync(this IFormFile file, IStorageManager storage, string path = "", string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsync(path, file, StorageHelpers.WithVisibility(options, StorageVisibility.Public), ct);

    public static Task<string?> StorePubliclyAsAsync(this IFormFile file, IStorageManager storage, string path, string name, string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsAsync(path, file, name, StorageHelpers.WithVisibility(options, StorageVisibility.Public), ct);

    public static Task<string?> StoreAsync(this ValidationFile file, IStorageManager storage, string path = "", string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsync(path, file, options, ct);

    public static Task<string?> StoreAsAsync(this ValidationFile file, IStorageManager storage, string path, string name, string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsAsync(path, file, name, options, ct);

    /// <summary>Laravel's <c>storeAs($name)</c> with no directory: stores at the root of the default disk.</summary>
    public static Task<string?> StoreAsAsync(this ValidationFile file, IStorageManager storage, string name)
        => storage.Disk().PutFileAsAsync(string.Empty, file, name);

    public static Task<string?> StorePubliclyAsync(this ValidationFile file, IStorageManager storage, string path = "", string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsync(path, file, StorageHelpers.WithVisibility(options, StorageVisibility.Public), ct);

    public static Task<string?> StorePubliclyAsAsync(this ValidationFile file, IStorageManager storage, string path, string name, string? disk = null, StorageWriteOptions? options = null, CancellationToken ct = default)
        => storage.Disk(disk).PutFileAsAsync(path, file, name, StorageHelpers.WithVisibility(options, StorageVisibility.Public), ct);
}
