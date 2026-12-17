using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.IO;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LaraNet.Storage;

/// <summary>
/// Local filesystem disk driver matching Laravel's <c>LocalFilesystemAdapter</c> and Flysystem's local adapter.
/// The root directory is opened once, when the disk is built, and every operation goes through that handle without
/// following symbolic links (see <c>SecureRoot</c>): a link anywhere below the root is refused, listings skip links,
/// metadata and bytes come from the same descriptor, and writes are atomic (a private temporary sibling renamed into
/// place). This is stricter than Flysystem's <c>DISALLOW_LINKS</c>, which only refuses links while listing.
/// </summary>
public sealed class LocalDisk : IStorageDisk, IDisposable
{
    private readonly string _name;
    private readonly LocalDiskOptions _options;
    private readonly SecureRoot _root;
    private readonly UrlSigner? _urlSigner;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly ServeIdentity _serve;
    private Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string>? _temporaryUrlCallback;
    private Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl>? _temporaryUploadUrlCallback;

    // Append and prepend are read-modify-write: one lock stripe per path serializes them within the process.
    private static readonly SemaphoreSlim[] WriteLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Which served disk and key prefix signed URLs name (a scope signs its parent's disk and its own prefix).
    /// <paramref name="Registration"/> is the entry <c>AddStorage</c> froze for the disk; without one the disk cannot
    /// sign storage URLs.
    /// </summary>
    internal sealed record ServeIdentity(string Disk, LocalDiskOptions Options, string KeyPrefix, ServedDisk? Registration);

    /// <summary>
    /// A local disk over <see cref="LocalDiskOptions.Root"/>. A disk built with this constructor is not registered with
    /// the storage handler, so it cannot sign temporary URLs even with <see cref="LocalDiskOptions.Serve"/> set; register
    /// the disk in <c>AddStorage(...)</c> and resolve it through <see cref="IStorageManager.Disk"/>, or use
    /// <see cref="BuildTemporaryUrlsUsing"/>.
    /// </summary>
    public LocalDisk(
        string name,
        LocalDiskOptions options,
        UrlSigner? urlSigner = null,
        ILogger? logger = null,
        TimeProvider? time = null)
        : this(name, options, urlSigner, logger, time, registration: null)
    {
    }

    /// <summary>The storage manager's constructor: <paramref name="registration"/> lets the disk sign under its prefix.</summary>
    internal LocalDisk(
        string name,
        LocalDiskOptions options,
        UrlSigner? urlSigner,
        ILogger? logger,
        TimeProvider? time,
        ServedDisk? registration)
    {
        _name = name ?? throw new ArgumentNullException(nameof(name));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _urlSigner = urlSigner;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _root = SecureRoot.Open(options.Root, create: true, createMode: DirectoryMode(DefaultDirectoryVisibility));
        _serve = new ServeIdentity(name, options, string.Empty, registration);
    }

    private LocalDisk(string name, LocalDiskOptions options, SecureRoot root, UrlSigner? urlSigner, ILogger? logger, TimeProvider time, ServeIdentity serve)
    {
        _name = name;
        _options = options;
        _root = root;
        _urlSigner = urlSigner;
        _logger = logger;
        _time = time;
        _serve = serve;
    }

    public DiskOptions Options => _options;

    /// <summary>The disk name this instance was built for.</summary>
    public string Name => _name;

    /// <summary>The absolute root directory (for display and <see cref="Path"/>; access always goes through the handle).</summary>
    public string Root => _root.FullPath;

    public bool ProvidesTemporaryUrls => _temporaryUrlCallback is not null || (_serve.Options.Serve && _serve.Registration is not null);

    internal ServeIdentity Serving => _serve;

    public void Dispose() => _root.Dispose();

    /// <summary>
    /// A disk rooted at <paramref name="prefix"/> below this one, with its own directory handle, inheriting this disk's
    /// settings except those the scope sets (Laravel's <c>createScopedDriver</c>: visibility and throw).
    /// <paramref name="signAsSelf"/> makes signed URLs name <paramref name="name"/> (a disk's own <c>Prefix</c> option);
    /// otherwise they name this disk with the prefix in the key (a scoped disk).
    /// </summary>
    internal LocalDisk CreateScope(string name, string prefix, DiskOptions? overrides, bool signAsSelf)
    {
        var clean = PathNormalizer.Normalize(prefix, allowEmpty: true);
        if (clean.Length == 0)
            throw new InvalidOperationException($"Disk [{name}] needs a non-empty prefix; an empty scope would expose the whole parent disk.");
        var options = new LocalDiskOptions
        {
            Root = System.IO.Path.Combine(_root.FullPath, clean.Replace('/', System.IO.Path.DirectorySeparatorChar)),
            Url = (_options.Url ?? "/storage").TrimEnd('/') + "/" + clean,
            Throw = overrides is { ThrowIsSet: true } ? overrides.Throw : _options.Throw,
            Report = _options.Report || (overrides?.Report ?? false),
            RetainVisibility = _options.RetainVisibility,
            Serve = _options.Serve,
            ServeRoutePrefix = _options.ServeRoutePrefix,
            MaxTemporaryUrlLifetime = _options.MaxTemporaryUrlLifetime,
            DirectoryVisibility = _options.DirectoryVisibility,
            Permissions = _options.Permissions,
        };
        // Visibility stays unset unless the scope or its parent sets it, so rewrites keep an existing file's mode (N7).
        if (overrides is { VisibilityIsSet: true })
            options.Visibility = overrides.Visibility;
        else if (_options.VisibilityIsSet)
            options.Visibility = _options.Visibility;
        var root = _root.OpenDirectory(clean, create: true, DirectoryMode(DefaultDirectoryVisibility));
        // A disk's own Prefix signs as that disk with its configured (unprefixed) options: the serve route resolves
        // the disk by name, which already applies the prefix, so the prefix must not appear again in the URL.
        var serve = signAsSelf
            ? new ServeIdentity(name, _options, string.Empty, _serve.Registration)
            : _serve with { KeyPrefix = PathNormalizer.Join(_serve.KeyPrefix, clean) };
        return new LocalDisk(name, options, root, _urlSigner, _logger, _time, serve);
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private StorageVisibility DefaultDirectoryVisibility => _options.DirectoryVisibility ?? _options.Visibility;

    private UnixFileMode FileMode(StorageVisibility visibility)
        => visibility == StorageVisibility.Public ? _options.Permissions.FilePublic : _options.Permissions.FilePrivate;

    private UnixFileMode DirectoryMode(StorageVisibility visibility)
        => visibility == StorageVisibility.Public ? _options.Permissions.DirectoryPublic : _options.Permissions.DirectoryPrivate;

    private UnixFileMode WriteFileMode(StorageWriteOptions? options) => FileMode(options?.Visibility ?? _options.Visibility);

    private UnixFileMode WriteDirectoryMode(StorageWriteOptions? options) => DirectoryMode(options?.DirectoryVisibility ?? DefaultDirectoryVisibility);

    private static string Rel(string? path, bool allowEmpty = false) => PathNormalizer.Normalize(path, allowEmpty);

    /// <summary>Normalizes a key for an existence check: a key beyond the length bounds cannot exist.</summary>
    private static bool TryRel(string? path, bool allowEmpty, out string rel)
    {
        try
        {
            rel = Rel(path, allowEmpty);
            return true;
        }
        catch (StorageKeyTooLongException)
        {
            rel = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Laravel's error policy: a link or traversal always throws; cancellation propagates; otherwise throw when the
    /// disk throws, or report (when enabled) and return <paramref name="fallback"/>.
    /// </summary>
    private T Fail<T>(Exception ex, T fallback, string operation, string path)
    {
        switch (ex)
        {
            case OperationCanceledException:
            case StoragePathTraversalException:
                ExceptionDispatchInfo.Capture(ex).Throw();
                break;
            case SecureFsLinkException:
                throw new StoragePathTraversalException($"Storage path '{path}' reaches a symbolic link; links inside a disk are never followed.");
        }
        var wrapped = ex as StorageException ?? new StorageException($"Unable to {operation} at location: {path}. {ex.Message}", ex);
        if (_options.Throw)
            throw wrapped;
        if (_options.Report)
            _logger?.LogError(wrapped, "Storage disk '{Disk}' could not {Operation} '{Path}'.", _name, operation, path);
        return fallback;
    }

    private static StorageException MetadataError(string path, string what, Exception? inner = null)
        => inner is null
            ? new StorageException($"Unable to retrieve the {what} for file at location: {path}.")
            : new StorageException($"Unable to retrieve the {what} for file at location: {path}. {inner.Message}", inner);

    private static SemaphoreSlim LockFor(string fullPath)
        => WriteLocks[(int)((uint)StringComparer.Ordinal.GetHashCode(fullPath) % (uint)WriteLocks.Length)];

    private SecureEntry StatChecked(string rel)
    {
        try
        {
            return _root.Stat(rel);
        }
        catch (SecureFsLinkException)
        {
            throw new StoragePathTraversalException($"Storage path '{rel}' reaches a symbolic link; links inside a disk are never followed.");
        }
    }

    private static void ThrowIfLink(SecureEntry entry, string rel)
    {
        if (entry.Kind == SecureEntryKind.Link)
            throw new StoragePathTraversalException($"Storage path '{rel}' is a symbolic link; links inside a disk are never followed.");
    }

    // ------------------------------------------------------------------------------------------------ existence

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        if (!TryRel(path, true, out var rel))
            return Task.FromResult(false);
        var entry = StatChecked(rel);
        ThrowIfLink(entry, path);
        return Task.FromResult(entry.Kind is SecureEntryKind.File or SecureEntryKind.Directory);
    }

    public async Task<bool> MissingAsync(string path, CancellationToken ct = default)
        => !await ExistsAsync(path, ct).ConfigureAwait(false);

    public Task<bool> FileExistsAsync(string path, CancellationToken ct = default)
    {
        if (!TryRel(path, false, out var rel))
            return Task.FromResult(false);
        var entry = StatChecked(rel);
        ThrowIfLink(entry, path);
        return Task.FromResult(entry.Kind == SecureEntryKind.File);
    }

    public async Task<bool> FileMissingAsync(string path, CancellationToken ct = default)
        => !await FileExistsAsync(path, ct).ConfigureAwait(false);

    public Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default)
    {
        if (!TryRel(path, true, out var rel))
            return Task.FromResult(false);
        var entry = StatChecked(rel);
        ThrowIfLink(entry, path);
        return Task.FromResult(entry.Kind == SecureEntryKind.Directory);
    }

    public async Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default)
        => !await DirectoryExistsAsync(path, ct).ConfigureAwait(false);

    /// <summary>The absolute path a key maps to, computed lexically (Laravel's <c>path()</c>); never used for access.</summary>
    public string Path(string path)
    {
        var rel = Rel(path, allowEmpty: true);
        return rel.Length == 0 ? _root.FullPath : System.IO.Path.Combine(_root.FullPath, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
    }

    // ------------------------------------------------------------------------------------------------ reads

    /// <summary>Opens a regular file; a missing file returns null; a link throws.</summary>
    private SecureFile? TryOpen(string rel)
    {
        try
        {
            return _root.OpenFile(rel);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (SecureFsLinkException)
        {
            throw new StoragePathTraversalException($"Storage path '{rel}' reaches a symbolic link; links inside a disk are never followed.");
        }
    }

    private T Missing<T>(string path, T fallback, string operation)
        => Fail(new StorageException($"Unable to {operation} file at location: {path}. File not found."), fallback, operation, path);

    public async Task<byte[]?> GetAsync(string path, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path);
            using var file = TryOpen(rel);
            if (file is null)
                return Missing<byte[]?>(path, null, "read");
            var length = file.Info.Length;
            if (length > Array.MaxLength)
                throw new StorageException($"File '{path}' is too large to read into memory; use ReadStreamAsync.");
            var bytes = new byte[length];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = await RandomAccess.ReadAsync(file.Handle, bytes.AsMemory(read), read, ct).ConfigureAwait(false);
                if (n == 0)
                    break;
                read += n;
            }
            return read == bytes.Length ? bytes : bytes[..read];
        }
        catch (Exception ex) when (ex is not StoragePathTraversalException)
        {
            return Fail<byte[]?>(ex, null, "read", path);
        }
    }

    public async Task<string?> GetStringAsync(string path, CancellationToken ct = default)
    {
        var bytes = await GetAsync(path, ct).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public async Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default)
    {
        var bytes = await GetAsync(path, ct).ConfigureAwait(false);
        return StorageHelpers.DeserializeJson(bytes, jsonTypeInfo);
    }

    public async Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default)
    {
        var bytes = await GetAsync(path, ct).ConfigureAwait(false);
        return StorageHelpers.ParseJson(bytes);
    }

    public Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path);
            var file = TryOpen(rel);
            if (file is null)
                return Task.FromResult(Missing<Stream?>(path, null, "read"));
            return Task.FromResult<Stream?>(file.OpenStream());
        }
        catch (Exception ex) when (ex is not StoragePathTraversalException)
        {
            return Task.FromResult(Fail<Stream?>(ex, null, "read", path));
        }
    }

    public async Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default)
    {
        var bytes = await GetAsync(path, ct).ConfigureAwait(false);
        if (bytes is not null)
            await DeleteAsync(path, ct).ConfigureAwait(false);
        return bytes;
    }

    // ------------------------------------------------------------------------------------------------ responses

    public Task<Response> ResponseAsync(
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string disposition = "inline",
        CancellationToken ct = default)
    {
        string rel;
        try
        {
            rel = Rel(path);
        }
        catch (StorageKeyTooLongException)
        {
            return Task.FromResult(Response.Error("File not found.", 404));
        }
        return BuildResponseAsync(rel, name, headers, disposition, sandboxed: false, ct);
    }

    /// <summary>
    /// Builds a response without holding the file open: the file is opened here for its metadata and MIME sniff and
    /// closed again, and the body is read from a second open made only when the response is written (never for HEAD,
    /// 304 or 416). That open must reach the same file (device, inode, length and modification time); a file that was
    /// replaced, changed or removed in between fails the response instead of sending other bytes. A response that is
    /// never written holds no descriptor.
    /// </summary>
    internal async Task<Response> BuildResponseAsync(
        string rel,
        string? name,
        IReadOnlyDictionary<string, string>? headers,
        string disposition,
        bool sandboxed,
        CancellationToken ct)
    {
        SecureEntry info;
        string mime;
        using (var file = TryOpen(rel))
        {
            if (file is null)
                return sandboxed ? StorageResponseBuilder.Refusal("File not found.", 404) : Response.Error("File not found.", 404);
            var head = new byte[(int)Math.Min(4096, file.Info.Length)];
            var read = head.Length == 0 ? 0 : await RandomAccess.ReadAsync(file.Handle, head, 0, ct).ConfigureAwait(false);
            mime = StorageMimeDetector.Detect(rel, head.AsSpan(0, read));
            info = file.Info;
        }
        var etag = StorageResponseBuilder.WeakETag(info.Length, info.MtimeSeconds, info.MtimeNanoseconds, info.Inode);
        var meta = new StorageObjectMeta(info.Length, DateTimeOffset.FromUnixTimeSeconds(info.MtimeSeconds), mime, etag);
        var displayName = name ?? rel[(rel.LastIndexOf('/') + 1)..];
        return StorageResponseBuilder.Build(meta, displayName, disposition, headers,
            (body, start, length, token) => CopySameFileAsync(rel, info, body, start, length, token), owner: null, sandboxed, _time);
    }

    /// <summary>Reopens <paramref name="rel"/> for a response body and sends a range of it, if it is still the file described by <paramref name="expected"/>.</summary>
    private async Task CopySameFileAsync(string rel, SecureEntry expected, Stream body, long start, long length, CancellationToken ct)
    {
        SecureFile? file;
        try
        {
            file = TryOpen(rel);
        }
        catch (ObjectDisposedException)
        {
            throw new StorageException($"The disk [{_name}] was disposed before the response for '{rel}' was written.");
        }
        using (file)
        {
            var info = file?.Info;
            if (file is null || info is not { } now || now.Inode != expected.Inode || now.Device != expected.Device ||
                now.Length != expected.Length || now.MtimeSeconds != expected.MtimeSeconds || now.MtimeNanoseconds != expected.MtimeNanoseconds)
                throw new StorageException($"'{rel}' was replaced, changed or removed after its response was prepared; nothing else is sent in its place.");
            await CopyRangeAsync(file.Handle, body, start, length, ct).ConfigureAwait(false);
        }
    }

    private static async Task CopyRangeAsync(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Stream body, long start, long length, CancellationToken ct)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var offset = start;
            var remaining = length;
            while (remaining > 0)
            {
                var n = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), offset, ct).ConfigureAwait(false);
                if (n == 0)
                    throw new StorageException($"The file ended {remaining} bytes early; it was truncated while it was being sent.");
                await body.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                offset += n;
                remaining -= n;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public Task<Response> DownloadAsync(
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default)
        => ResponseAsync(path, name, headers, "attachment", ct);

    public Task<Response> ServeAsync(
        Request request,
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default)
    {
        // Laravel's serve(): a download=1 query is a LaraNet extension (Laravel 12.77 always serves inline).
        var disposition = request.Query("download") is not null ? "attachment" : "inline";
        return ResponseAsync(path, name, headers, disposition, ct);
    }

    // ------------------------------------------------------------------------------------------------ writes

    private async Task<bool> WriteAsync(string path, Func<Stream, CancellationToken, Task> write, StorageWriteOptions? options, string operation, CancellationToken ct)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path);
            // Flysystem sets a file's visibility on write only when one is given (the write's options, or the disk's
            // configured visibility); otherwise rewriting an existing file (put, append, prepend) keeps its mode.
            var keepExistingMode = options?.Visibility is null && !_options.VisibilityIsSet;
            await _root.WriteAtomicAsync(rel, write, WriteFileMode(options), WriteDirectoryMode(options), ct, keepExistingMode).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, operation, path);
        }
    }

    public Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return WriteAsync(path, (stream, token) => stream.WriteAsync(contents, token).AsTask(), options, "write", ct);
    }

    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutAsync(path, Encoding.UTF8.GetBytes(contents ?? string.Empty), options, ct);

    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => WriteStreamAsync(path, contents, options, ct);

    public Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return WriteAsync(path, (target, token) =>
        {
            StorageHelpers.Rewind(stream);
            return StorageHelpers.CopyStreamAsync(stream, target, token);
        }, options, "write", ct);
    }

    public Task<string?> PutFileAsync(string path, IFormFile file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFileAsAsync(path, file, StorageHelpers.HashName(file, null, StorageHelpers.GuessExtension(file)), options, ct);

    public Task<string?> PutFileAsync(string path, ValidationFile file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFileAsAsync(path, file, StorageHelpers.HashName(file, null, StorageHelpers.GuessExtension(file)), options, ct);

    public Task<string?> PutFileAsync(string path, FileInfo file, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFileAsAsync(path, file, StorageHelpers.HashName(file, null, StorageHelpers.GuessExtension(file)), options, ct);

    public Task<string?> PutFileAsAsync(string path, IFormFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFromAsync(path, name, file.OpenReadStream, options, ct);

    public Task<string?> PutFileAsAsync(string path, ValidationFile file, string name, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFromAsync(path, name, file.OpenReadStream, options, ct);

    public Task<string?> PutFileAsAsync(string path, FileInfo file, string name, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutFromAsync(path, name, file.OpenRead, options, ct);

    private async Task<string?> PutFromAsync(string path, string name, Func<Stream> open, StorageWriteOptions? options, CancellationToken ct)
    {
        var target = PathNormalizer.Join(path, PathNormalizer.Normalize(name));
        Stream stream;
        try
        {
            stream = open();
        }
        catch (Exception ex)
        {
            return Fail<string?>(ex, null, "write", target);
        }
        await using (stream.ConfigureAwait(false))
            return await WriteStreamAsync(target, stream, options, ct).ConfigureAwait(false) ? target : null;
    }

    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default)
        => ConcatenateAsync(path, data, separator, append: false, "prepend", ct);

    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default)
        => ConcatenateAsync(path, data, separator, append: true, "append", ct);

    /// <summary>
    /// Laravel's append/prepend (<c>put(get().separator.data)</c>), byte for byte and atomic: the existing bytes are
    /// streamed from an open handle into the replacement, and one in-process lock per path serializes writers. A file
    /// that exists but cannot be read is an error, never "missing", so it is not overwritten.
    /// </summary>
    private async Task<bool> ConcatenateAsync(string path, string data, string separator, bool append, string operation, CancellationToken ct)
    {
        string rel;
        try
        {
            rel = Rel(path);
        }
        catch (StorageKeyTooLongException ex)
        {
            return Fail(ex, false, operation, path);
        }
        var gate = LockFor(Path(rel));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = StatChecked(rel);
            ThrowIfLink(entry, path);
            var dataBytes = Encoding.UTF8.GetBytes(data ?? string.Empty);
            if (entry.Kind == SecureEntryKind.Missing)
                return await PutAsync(path, dataBytes, ct: ct).ConfigureAwait(false);

            SecureFile existing;
            try
            {
                existing = _root.OpenFile(rel);
            }
            catch (Exception ex)
            {
                return Fail(ex, false, operation, path);
            }
            using (existing)
            {
                var separatorBytes = Encoding.UTF8.GetBytes(separator ?? string.Empty);
                return await WriteAsync(path, async (target, token) =>
                {
                    if (!append)
                    {
                        await target.WriteAsync(dataBytes, token).ConfigureAwait(false);
                        await target.WriteAsync(separatorBytes, token).ConfigureAwait(false);
                    }
                    await CopyRangeAsync(existing.Handle, target, 0, existing.Info.Length, token).ConfigureAwait(false);
                    if (append)
                    {
                        await target.WriteAsync(separatorBytes, token).ConfigureAwait(false);
                        await target.WriteAsync(dataBytes, token).ConfigureAwait(false);
                    }
                }, null, operation, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // ------------------------------------------------------------------------------------------------ mutations

    public Task<bool> DeleteAsync(string path, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path);
            _root.DeleteFile(rel);
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail(ex, false, "delete", path));
        }
    }

    public async Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var ok = true;
        foreach (var path in paths)
        {
            if (!await DeleteAsync(path, ct).ConfigureAwait(false))
                ok = false;
        }
        return ok;
    }

    public async Task<bool> CopyAsync(string from, string to, CancellationToken ct = default)
    {
        string source = string.Empty;
        string target = string.Empty;
        try
        {
            source = Rel(from);
            target = Rel(to);
            using var file = TryOpen(source) ?? throw new StorageException($"Unable to copy file from {from} to {to}. Source not found.");
            var mode = _options.RetainVisibility && !OperatingSystem.IsWindows()
                ? file.Info.Mode & (UnixFileMode)0x1FF
                : FileMode(_options.Visibility);
            await _root.WriteAtomicAsync(target, (stream, token) => CopyRangeAsync(file.Handle, stream, 0, file.Info.Length, token),
                mode, DirectoryMode(DefaultDirectoryVisibility), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "copy", $"{from} -> {to}");
        }
    }

    public Task<bool> MoveAsync(string from, string to, CancellationToken ct = default)
    {
        string source = string.Empty;
        string target = string.Empty;
        try
        {
            source = Rel(from);
            target = Rel(to);
            _root.Rename(source, target, DirectoryMode(DefaultDirectoryVisibility));
            if (!_options.RetainVisibility)
                _root.SetMode(target, FileMode(_options.Visibility));
            return Task.FromResult(true);
        }
        catch (FileNotFoundException ex)
        {
            return Task.FromResult(Fail(new StorageException($"Unable to move file from {from} to {to}. Source not found.", ex), false, "move", $"{from} -> {to}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail(ex, false, "move", $"{from} -> {to}"));
        }
    }

    // ------------------------------------------------------------------------------------------------ visibility

    /// <summary>
    /// Flysystem's PortableVisibilityConverter: a mode equal to the configured public mode is public, equal to the
    /// private mode is private, and anything else is public (<c>inverseForFile</c>/<c>inverseForDirectory</c>).
    /// Missing paths throw (UnableToRetrieveMetadata), whatever <c>Throw</c> says.
    /// </summary>
    public Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default)
    {
        var entry = StatChecked(Rel(path, allowEmpty: true));
        ThrowIfLink(entry, path);
        if (entry.Kind is not (SecureEntryKind.File or SecureEntryKind.Directory))
            throw MetadataError(path, "visibility");
        if (OperatingSystem.IsWindows())
            return Task.FromResult(_options.Visibility);
        var mode = entry.Mode & (UnixFileMode)0x1FF;
        var (publicMode, privateMode) = entry.Kind == SecureEntryKind.Directory
            ? (_options.Permissions.DirectoryPublic, _options.Permissions.DirectoryPrivate)
            : (_options.Permissions.FilePublic, _options.Permissions.FilePrivate);
        var visibility = mode == (publicMode & (UnixFileMode)0x1FF) ? StorageVisibility.Public
            : mode == (privateMode & (UnixFileMode)0x1FF) ? StorageVisibility.Private
            : StorageVisibility.Public;
        return Task.FromResult(visibility);
    }

    public Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path, allowEmpty: true);
            var entry = _root.Stat(rel);
            ThrowIfLink(entry, path);
            if (entry.Kind is not (SecureEntryKind.File or SecureEntryKind.Directory))
                throw new StorageException($"Unable to set visibility for file {path}. File not found.");
            _root.SetMode(rel, entry.Kind == SecureEntryKind.Directory ? DirectoryMode(visibility) : FileMode(visibility));
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail(ex, false, "set visibility", path));
        }
    }

    // ------------------------------------------------------------------------------------------------ metadata

    private SecureEntry FileEntry(string path, string what)
    {
        var entry = StatChecked(Rel(path));
        ThrowIfLink(entry, path);
        return entry.Kind == SecureEntryKind.File ? entry : throw MetadataError(path, what);
    }

    /// <summary>The size in bytes; a missing file throws (UnableToRetrieveMetadata) whatever <c>Throw</c> says, as in Laravel.</summary>
    public Task<long> SizeAsync(string path, CancellationToken ct = default)
        => Task.FromResult(FileEntry(path, "file_size").Length);

    public Task<long> LastModifiedAsync(string path, CancellationToken ct = default)
        => Task.FromResult(FileEntry(path, "last_modified").MtimeSeconds);

    public Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default)
        => Task.FromResult(FileEntry(path, "last_modified").LastModified);

    public async Task<string?> MimeTypeAsync(string path, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path);
            using var file = TryOpen(rel);
            if (file is null)
                return Fail<string?>(MetadataError(path, "mime_type"), null, "retrieve the mime type of", path);
            var head = new byte[(int)Math.Min(4096, file.Info.Length)];
            var read = head.Length == 0 ? 0 : await RandomAccess.ReadAsync(file.Handle, head, 0, ct).ConfigureAwait(false);
            return StorageMimeDetector.Detect(rel, head.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is not StoragePathTraversalException)
        {
            return Fail<string?>(ex, null, "retrieve the mime type of", path);
        }
    }

    public async Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default)
    {
        var algo = StorageHelpers.ValidateChecksumAlgorithm(algorithm);
        string rel = string.Empty;
        try
        {
            rel = Rel(path);
            using var file = TryOpen(rel);
            if (file is null)
                return Fail<string?>(MetadataError(path, "checksum"), null, "checksum", path);
            await using var stream = file.OpenStream();
            return await StorageHelpers.ComputeChecksumAsync(stream, algo, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StoragePathTraversalException)
        {
            return Fail<string?>(ex, null, "checksum", path);
        }
    }

    // ------------------------------------------------------------------------------------------------ URLs

    /// <summary>
    /// Laravel's local <c>url()</c>: the configured URL (or <c>/storage</c>) and the key, concatenated as given. Names
    /// with spaces, <c>#</c> or <c>?</c> are not percent-encoded, as in Laravel; encode them or use temporary URLs.
    /// </summary>
    public string Url(string path)
    {
        var clean = PathNormalizer.Normalize(path, allowEmpty: true);
        return (_options.Url ?? "/storage").TrimEnd('/') + "/" + clean;
    }

    /// <summary>Query names a temporary URL reserves for itself; options may not use them.</summary>
    internal static readonly string[] ReservedQueryNames = ["path", "expires", "signature", "upload"];

    /// <summary>
    /// A signed URL served by the storage handler: <c>{prefix}/{key}?expires={unix}[&amp;options]&amp;signature=…</c>,
    /// byte-identical to Laravel's. Only a disk registered as served in <c>AddStorage</c> and resolved through the
    /// storage manager can sign, and only under the prefix computed at registration: each such prefix is unique and
    /// non-overlapping, and the signature covers the prefix, the exact key and the expiry; options cannot replace
    /// reserved parameters. A disk built with the constructor, by a custom driver or from options added or replaced
    /// after <c>AddStorage</c> throws <see cref="NotSupportedException"/>, as a disk without
    /// <see cref="LocalDiskOptions.Serve"/> does, unless <see cref="BuildTemporaryUrlsUsing"/> is set. The expiration
    /// must be in the future and no further away than <see cref="LocalDiskOptions.MaxTemporaryUrlLifetime"/>.
    /// </summary>
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null)
    {
        var clean = PathNormalizer.Normalize(path);
        if (_temporaryUrlCallback is not null)
            return _temporaryUrlCallback(clean, expiration, options);

        if (!_serve.Options.Serve)
            throw new NotSupportedException("This driver does not support creating temporary URLs. Set Serve = true on the disk or register BuildTemporaryUrlsUsing.");
        if (_serve.Registration is not { } registration)
        {
            throw new NotSupportedException(
                $"Storage disk [{_serve.Disk}] was not registered as a served disk in AddStorage(...), so the storage handler " +
                "would not serve its files and it cannot sign temporary URLs. Disks built with the LocalDisk constructor or a " +
                "custom driver, and disks added to StorageOptions after AddStorage, are not served. Register the disk with " +
                "Serve = true in AddStorage(...) and resolve it through IStorageManager.Disk(...), or use BuildTemporaryUrlsUsing(...).");
        }
        if (_urlSigner is null)
            throw new InvalidOperationException("Local temporary URLs require services.AddSignedUrls().");

        var parameters = new List<(string Name, string Value)>();
        if (options is not null)
        {
            foreach (var (optionName, value) in options)
            {
                // Compared without case: a query name differing only in case must not shadow a reserved one.
                if (ReservedQueryNames.Contains(optionName, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"\"{optionName}\" is reserved in storage temporary URLs and cannot be passed as an option.", nameof(options));
                parameters.Add((optionName, value));
            }
        }

        var now = _time.GetUtcNow();
        if (expiration.ToUnixTimeSeconds() <= now.ToUnixTimeSeconds())
            throw new ArgumentOutOfRangeException(nameof(expiration), expiration, "The expiration of a temporary URL must be in the future.");
        if (expiration - now > _serve.Options.MaxTemporaryUrlLifetime)
            throw new ArgumentOutOfRangeException(nameof(expiration), expiration, $"A temporary URL may not live longer than {_serve.Options.MaxTemporaryUrlLifetime}.");

        parameters.Add(("expires", expiration.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        parameters.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        var key = PathNormalizer.Join(_serve.KeyPrefix, clean);
        // The prefix frozen at registration, never the live options: a ServeRoutePrefix changed later cannot move the URL.
        var builder = new StringBuilder(registration.Prefix);
        foreach (var segment in key.Split('/'))
            builder.Append('/').Append(Uri.EscapeDataString(segment));
        var separator = '?';
        foreach (var (name, value) in parameters)
        {
            builder.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value ?? string.Empty));
            separator = '&';
        }

        var signed = _urlSigner.SignRelative(builder.ToString());
        return _urlSigner.Root is { Length: > 0 } root ? root.TrimEnd('/') + signed : signed;
    }

    /// <summary>
    /// Temporary upload URLs need a callback (BuildTemporaryUploadUrlsUsing). Laravel 12 also serves a signed PUT
    /// route for local disks; LaraNet leaves that out (see docs/parity/storage.md).
    /// </summary>
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null)
    {
        var clean = PathNormalizer.Normalize(path);
        return _temporaryUploadUrlCallback is not null
            ? _temporaryUploadUrlCallback(clean, expiration, options)
            : throw new NotSupportedException("This driver does not support creating temporary upload URLs.");
    }

    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback)
        => _temporaryUrlCallback = callback ?? throw new ArgumentNullException(nameof(callback));

    public void BuildTemporaryUploadUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl> callback)
        => _temporaryUploadUrlCallback = callback ?? throw new ArgumentNullException(nameof(callback));

    // ------------------------------------------------------------------------------------------------ listings

    public Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default)
        => Task.FromResult(List(directory, recursive, files: true));

    public Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default)
        => FilesAsync(directory, recursive: true, ct);

    public Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default)
        => Task.FromResult(List(directory, recursive, files: false));

    public Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default)
        => DirectoriesAsync(directory, recursive: true, ct);

    /// <summary>
    /// Lists without following links: links (and the disk's own temporary files) are skipped, and a directory reached
    /// through a link lists as empty. Results are sorted by ordinal key (Flysystem returns backend order).
    /// </summary>
    private IReadOnlyList<string> List(string? directory, bool recursive, bool files)
    {
        var start = Rel(directory ?? string.Empty, allowEmpty: true);
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            List<SecureDirEntry> entries;
            try
            {
                entries = _root.List(current);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or SecureFsLinkException)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                if (SecureRoot.IsTemporaryName(entry.Name))
                    continue;
                var key = current.Length == 0 ? entry.Name : current + "/" + entry.Name;
                // A key no operation could name (made outside the disk) is not listed, nor descended into.
                if (!PathNormalizer.WithinBounds(key))
                    continue;
                if (entry.Kind == SecureEntryKind.Directory)
                {
                    if (!files)
                        results.Add(key);
                    if (recursive)
                        pending.Push(key);
                }
                else if (entry.Kind == SecureEntryKind.File && files)
                {
                    results.Add(key);
                }
            }
        }
        results.Sort(StringComparer.Ordinal);
        return results;
    }

    public Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(path, allowEmpty: true);
            _root.CreateDirectory(rel, DirectoryMode(DefaultDirectoryVisibility));
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail(ex, false, "create directory", path));
        }
    }

    /// <summary>Deletes a directory and its contents (links are removed, never followed); the root is only emptied.</summary>
    public Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default)
    {
        string rel = string.Empty;
        try
        {
            rel = Rel(directory, allowEmpty: true);
            _root.DeleteDirectory(rel);
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            return Task.FromResult(Fail(ex, false, "delete directory", directory));
        }
    }
}
