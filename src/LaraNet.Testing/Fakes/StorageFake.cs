using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's <c>Storage::fake()</c> and <c>Storage::persistentFake()</c>. Replaces a named disk (or the default disk)
/// with an isolated local temporary disk and provides Laravel's storage assertions.
/// </summary>
public static class Storage
{
    public static FakeStorageDisk Fake(TestApplication app, string? disk = null, Action<LocalDiskOptions>? configure = null)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => Fake(app.Services, disk, configure));

    public static FakeStorageDisk Fake(IServiceProvider services, string? disk = null, Action<LocalDiskOptions>? configure = null)
        => CreateFake(services, disk, persistent: false, configure);

    public static FakeStorageDisk PersistentFake(TestApplication app, string? disk = null, Action<LocalDiskOptions>? configure = null)
        => (app ?? throw new ArgumentNullException(nameof(app))).Track(() => PersistentFake(app.Services, disk, configure));

    public static FakeStorageDisk PersistentFake(IServiceProvider services, string? disk = null, Action<LocalDiskOptions>? configure = null)
        => CreateFake(services, disk, persistent: true, configure);

    /// <summary>
    /// Laravel's <c>Storage::fake</c>: a local disk under an owned, per-application test root (the app's base
    /// directory, like Laravel's storage/framework/testing/disks), keeping the original disk's <c>throw</c> and
    /// installing Laravel's fake temporary URL and upload URL builders. The root is fixed; a configure callback that
    /// moves it is refused rather than silently ignored.
    /// </summary>
    private static FakeStorageDisk CreateFake(IServiceProvider services, string? disk, bool persistent, Action<LocalDiskOptions>? configure)
    {
        var manager = (services ?? throw new ArgumentNullException(nameof(services))).GetService<IStorageManager>() as StorageManager
            ?? throw new InvalidOperationException("Storage.Fake needs the application's storage manager: call services.AddStorage(...).");

        var diskName = string.IsNullOrEmpty(disk) ? manager.DefaultDisk : disk;
        var folder = $"{SanitizeSegment(diskName)}-{NameHash(diskName)}";
        var baseDir = System.IO.Path.Combine(AppContext.BaseDirectory, "laranet-testing", persistent ? "persistent-disks" : "disks");
        var root = persistent
            ? System.IO.Path.Combine(baseDir, folder)
            : System.IO.Path.Combine(baseDir, $"{folder}-{Environment.ProcessId}-{Guid.NewGuid():N}");

        var options = new LocalDiskOptions
        {
            Root = root,
            Throw = manager.ConfigFor(diskName)?.Throw ?? false,
        };
        configure?.Invoke(options);
        if (!string.Equals(options.Root, root, StringComparison.Ordinal))
            throw new InvalidOperationException($"Storage.Fake owns the root of the fake [{diskName}] disk ({root}); the configure callback may not move it.");

        Directory.CreateDirectory(root);
        var local = new LocalDisk(diskName, options);
        var urlRoot = (services.GetService<UrlSigner>()?.Root ?? "http://localhost").TrimEnd('/');
        local.BuildTemporaryUrlsUsing((path, expiration, _) =>
            $"{urlRoot}/{path}?expiration={expiration.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}");
        local.BuildTemporaryUploadUrlsUsing((path, expiration, _) => new TemporaryUploadUrl(
            $"{urlRoot}/{path}?upload=1&expiration={expiration.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
            new Dictionary<string, string>()));
        return new FakeStorageDisk(manager, diskName, local, root, deleteOnDispose: !persistent);
    }

    private static string SanitizeSegment(string name)
        => string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    /// <summary>Keeps names that sanitize alike (a/b and a_b) apart.</summary>
    private static string NameHash(string name)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..12];
}

/// <summary>
/// A faked storage disk returned by <see cref="Storage.Fake(TestApplication, string?, Action{LocalDiskOptions}?)"/>
/// or <see cref="Storage.PersistentFake(TestApplication, string?, Action{LocalDiskOptions}?)"/>.
/// Implements <see cref="IStorageDisk"/> and Laravel's <c>assertExists</c>, <c>assertMissing</c>, <c>assertCount</c>,
/// and <c>assertDirectoryEmpty</c> assertions.
/// </summary>
public sealed class FakeStorageDisk : IStorageDisk, IDisposable, IOwnedFake
{
    TestApplication? IOwnedFake.Owner { get; set; }
    bool IOwnedFake.IsLive => !_disposed;
    IOwnedFake? IOwnedFake.Previous => _previous as IOwnedFake;
    string IOwnedFake.Facade => $"Storage({_diskName})";

    private readonly StorageManager _manager;
    private readonly string _diskName;
    private readonly LocalDisk _inner;
    private readonly string _root;
    private readonly bool _deleteOnDispose;
    private readonly IStorageDisk? _previous;
    private bool _disposed;

    internal FakeStorageDisk(StorageManager manager, string diskName, LocalDisk inner, string root, bool deleteOnDispose)
    {
        _manager = manager;
        _diskName = diskName;
        _inner = inner;
        _root = root;
        _deleteOnDispose = deleteOnDispose;

        lock (FakeSlots.Gate)
        {
            _previous = manager.CurrentFake(diskName);
            manager.InstallFake(diskName, this);
        }
    }

    public string Root => _root;

    public void Dispose()
    {
        lock (FakeSlots.Gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _manager.RemoveFake(_diskName, this);
        }
        _inner.Dispose();

        if (_deleteOnDispose)
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp directory.
            }
        }
    }

    // ------------------------------------------------------------------ Assertions

    public FakeStorageDisk AssertExists(string path, string? content = null)
    {
        if (!_inner.ExistsAsync(path).GetAwaiter().GetResult())
            throw new AssertionFailedException($"Unable to find a file or directory at path [{path}].");

        if (content is not null)
        {
            var actual = _inner.GetStringAsync(path).GetAwaiter().GetResult();
            if (!string.Equals(actual, content, StringComparison.Ordinal))
                throw new AssertionFailedException($"File or directory [{path}] was found, but content [{actual}] does not match [{content}].");
        }

        return this;
    }

    public FakeStorageDisk AssertExists(string path, byte[] content)
    {
        if (!_inner.ExistsAsync(path).GetAwaiter().GetResult())
            throw new AssertionFailedException($"Unable to find a file or directory at path [{path}].");

        var actual = _inner.GetAsync(path).GetAwaiter().GetResult();
        if (actual is null || !actual.AsSpan().SequenceEqual(content))
            throw new AssertionFailedException($"File [{path}] was found, but its byte content does not match the expected {content.Length} bytes.");

        return this;
    }

    public FakeStorageDisk AssertExists(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            AssertExists(path);
        return this;
    }

    public FakeStorageDisk AssertMissing(string path)
    {
        if (_inner.ExistsAsync(path).GetAwaiter().GetResult())
            throw new AssertionFailedException($"Found unexpected file or directory at path [{path}].");
        return this;
    }

    public FakeStorageDisk AssertMissing(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            AssertMissing(path);
        return this;
    }

    public FakeStorageDisk AssertCount(string path, int count, bool recursive = false)
    {
        var files = _inner.FilesAsync(path, recursive).GetAwaiter().GetResult();
        if (files.Count != count)
            throw new AssertionFailedException($"Failed asserting that path [{path}] contains {count} files (found {files.Count}).");
        return this;
    }

    /// <summary>Laravel's assertDirectoryEmpty: no files anywhere below <paramref name="path"/>; empty subdirectories are allowed.</summary>
    public FakeStorageDisk AssertDirectoryEmpty(string path)
    {
        var files = _inner.AllFilesAsync(path).GetAwaiter().GetResult();
        if (files.Count > 0)
            throw new AssertionFailedException($"Directory [{path}] is not empty (found {files.Count} files).");
        return this;
    }

    // ------------------------------------------------------------------ IStorageDisk forwarding

    public DiskOptions Options => _inner.Options;
    public bool ProvidesTemporaryUrls => _inner.ProvidesTemporaryUrls;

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
    public Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default) => _inner.ReadAndDeleteAsync(path, ct);
    public Task<Response> ResponseAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, string disposition = "inline", CancellationToken ct = default)
        => _inner.ResponseAsync(path, name, headers, disposition, ct);
    public Task<Response> DownloadAsync(string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => _inner.DownloadAsync(path, name, headers, ct);
    public Task<Response> ServeAsync(Request request, string path, string? name = null, IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
        => _inner.ServeAsync(request, path, name, headers, ct);
    public Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutAsync(path, contents, options, ct);
    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutAsync(path, contents, options, ct);
    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutAsync(path, contents, options, ct);
    public Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.WriteStreamAsync(path, stream, options, ct);
    public Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutFileAsync(path, file, options, ct);
    public Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutFileAsAsync(path, file, name, options, ct);
    public Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutFileAsAsync(path, file, name, options, ct);
    public Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default) => _inner.PutFileAsAsync(path, file, name, options, ct);
    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => _inner.PrependAsync(path, data, separator, ct);
    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default) => _inner.AppendAsync(path, data, separator, ct);
    public Task<bool> DeleteAsync(string path, CancellationToken ct = default) => _inner.DeleteAsync(path, ct);
    public Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default) => _inner.DeleteAsync(paths, ct);
    public Task<bool> CopyAsync(string from, string to, CancellationToken ct = default) => _inner.CopyAsync(from, to, ct);
    public Task<bool> MoveAsync(string from, string to, CancellationToken ct = default) => _inner.MoveAsync(from, to, ct);
    public Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default) => _inner.GetVisibilityAsync(path, ct);
    public Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default) => _inner.SetVisibilityAsync(path, visibility, ct);
    public Task<long> SizeAsync(string path, CancellationToken ct = default) => _inner.SizeAsync(path, ct);
    public Task<long> LastModifiedAsync(string path, CancellationToken ct = default) => _inner.LastModifiedAsync(path, ct);
    public Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default) => _inner.LastModifiedUtcAsync(path, ct);
    public Task<string?> MimeTypeAsync(string path, CancellationToken ct = default) => _inner.MimeTypeAsync(path, ct);
    public Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default) => _inner.ChecksumAsync(path, algorithm, ct);
    public string Url(string path) => _inner.Url(path);
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => _inner.TemporaryUrl(path, expiration, options);
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null) => _inner.TemporaryUploadUrl(path, expiration, options);
    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback) => _inner.BuildTemporaryUrlsUsing(callback);
    public void BuildTemporaryUploadUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl> callback) => _inner.BuildTemporaryUploadUrlsUsing(callback);
    public Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => _inner.FilesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default) => _inner.AllFilesAsync(directory, ct);
    public Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default) => _inner.DirectoriesAsync(directory, recursive, ct);
    public Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default) => _inner.AllDirectoriesAsync(directory, ct);
    public Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default) => _inner.MakeDirectoryAsync(path, ct);
    public Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default) => _inner.DeleteDirectoryAsync(directory, ct);
}
