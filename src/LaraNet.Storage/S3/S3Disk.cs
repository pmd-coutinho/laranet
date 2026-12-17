using System.Buffers;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LaraNet.Storage.S3;

/// <summary>
/// S3-compatible disk driver built on <c>AWSSDK.S3</c> (v4, verified AOT-clean). Works with AWS S3, MinIO,
/// Cloudflare R2, DigitalOcean Spaces and other S3-compatible services.
/// </summary>
/// <remarks>
/// Canned ACLs are opt-in (<see cref="S3DiskOptions.UseAcls"/>): buckets with Object Ownership set to "bucket owner
/// enforced" reject every ACL, so by default no ACL is sent and a request for public visibility fails instead of
/// silently storing a private object. Presigned URLs are always SigV4 and live 1 second to 7 days.
/// </remarks>
public sealed class S3Disk : IStorageDisk, IDisposable
{
    private const int MinPartSize = 5 * 1024 * 1024;          // S3 minimum part size (all parts but the last)
    private const int MaxBufferedPartSize = 1024 * 1024 * 1024; // the largest part LaraNet buffers for unknown lengths
    private const long SinglePutLimit = 5L * 1024 * 1024 * 1024; // S3 maximum single PutObject size
    private const int MaxParts = 10_000;
    private const long MaxPresignSeconds = 604_800;           // SigV4 query-string authentication limit
    private const string AllUsersGroupUri = "http://acs.amazonaws.com/groups/global/AllUsers";
    private static readonly TimeSpan AbortTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Objects per ListObjectsV2 page (S3's maximum). Internal so tests can force pagination.</summary>
    internal static int ListPageSize = 1000;

    /// <summary>Objects larger than this are copied with UploadPartCopy (CopyObject's limit is 5 GiB).</summary>
    internal static long SingleCopyLimit = 5L * 1024 * 1024 * 1024;

    private static readonly string[] UploadOptionNames =
        ["Content-Type", "Content-Length", "Cache-Control", "Content-Disposition", "Content-Encoding"];

    private readonly string _name;
    private readonly S3DiskOptions _options;
    private readonly string _rootPrefix;
    private readonly IAmazonS3 _client;
    private readonly bool _ownsClient;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly ArrayPool<byte> _pool;
    private readonly Lock _presignLock = new();
    private AmazonS3Client? _presignClient;
    private Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string>? _temporaryUrlCallback;
    private Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl>? _temporaryUploadUrlCallback;

    public S3Disk(string name, S3DiskOptions options, IAmazonS3? client = null, ILogger? logger = null, TimeProvider? time = null)
        : this(name, options, client ?? CreateClient(options, null), ownsClient: client is null, logger, time, ArrayPool<byte>.Shared)
    {
    }

    internal S3Disk(string name, S3DiskOptions options, IAmazonS3 client, ArrayPool<byte> pool, ILogger? logger = null, TimeProvider? time = null)
        : this(name, options, client, ownsClient: false, logger, time, pool)
    {
    }

    private S3Disk(string name, S3DiskOptions options, IAmazonS3 client, bool ownsClient, ILogger? logger, TimeProvider? time, ArrayPool<byte> pool)
    {
        _name = name ?? throw new ArgumentNullException(nameof(name));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (options.MultipartThresholdBytes < 0 || options.MultipartThresholdBytes > SinglePutLimit)
            throw new ArgumentOutOfRangeException(nameof(options), $"S3DiskOptions.MultipartThresholdBytes must be between 0 and {SinglePutLimit} bytes.");
        if (options.MultipartConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "S3DiskOptions.MultipartConcurrency must be at least 1.");
        if (options.MultipartMaxBufferedBytes < MinPartSize)
            throw new ArgumentOutOfRangeException(nameof(options), $"S3DiskOptions.MultipartMaxBufferedBytes must be at least {MinPartSize} bytes.");
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _rootPrefix = string.IsNullOrEmpty(options.Root) ? string.Empty : PathNormalizer.Normalize(options.Root, allowEmpty: true);
        _client = client;
        _ownsClient = ownsClient;
    }

    public DiskOptions Options => _options;

    public bool ProvidesTemporaryUrls => true;

    public void Dispose()
    {
        if (_ownsClient)
            _client.Dispose();
        _presignClient?.Dispose();
    }

    /// <summary>
    /// Laravel's scoped driver for S3: the same bucket and client with the prefix appended to the root, every setting
    /// inherited, and only visibility and throw overridable (<c>FilesystemManager::createScopedDriver</c>).
    /// </summary>
    internal S3Disk CreateScope(string name, string prefix, DiskOptions? overrides, bool ownsClient = false)
    {
        var clean = PathNormalizer.Normalize(prefix, allowEmpty: true);
        if (clean.Length == 0)
            throw new InvalidOperationException($"Disk [{name}] needs a non-empty prefix; an empty scope would expose the whole parent disk.");
        var options = new S3DiskOptions
        {
            Key = _options.Key,
            Secret = _options.Secret,
            Token = _options.Token,
            Region = _options.Region,
            Bucket = _options.Bucket,
            Endpoint = _options.Endpoint,
            UsePathStyleEndpoint = _options.UsePathStyleEndpoint,
            Root = PathNormalizer.Join(_rootPrefix, clean),
            Url = _options.Url,
            TemporaryUrl = _options.TemporaryUrl,
            DefaultHeaders = new Dictionary<string, string>(_options.DefaultHeaders, StringComparer.OrdinalIgnoreCase),
            UseAcls = _options.UseAcls,
            MultipartThresholdBytes = _options.MultipartThresholdBytes,
            MultipartConcurrency = _options.MultipartConcurrency,
            MultipartMaxBufferedBytes = _options.MultipartMaxBufferedBytes,
            Visibility = overrides is { VisibilityIsSet: true } ? overrides.Visibility : _options.Visibility,
            Throw = overrides is { ThrowIsSet: true } ? overrides.Throw : _options.Throw,
            Report = _options.Report || (overrides?.Report ?? false),
            RetainVisibility = _options.RetainVisibility,
        };
        return new S3Disk(name, options, _client, ownsClient, _logger, _time, _pool);
    }

    private static AmazonS3Client CreateClient(S3DiskOptions options, string? endpointOverride)
    {
        var endpoint = endpointOverride ?? options.Endpoint;
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.UsePathStyleEndpoint,
        };

        if (!string.IsNullOrEmpty(endpoint))
        {
            config.ServiceURL = endpoint;
            config.AuthenticationRegion = string.IsNullOrEmpty(options.Region) ? "us-east-1" : options.Region;
            if (endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                config.UseHttp = true;
        }
        else if (!string.IsNullOrEmpty(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }

        if (!string.IsNullOrEmpty(options.Key) && !string.IsNullOrEmpty(options.Secret))
        {
            AWSCredentials creds = !string.IsNullOrEmpty(options.Token)
                ? new SessionAWSCredentials(options.Key, options.Secret, options.Token)
                : new BasicAWSCredentials(options.Key, options.Secret);
            return new AmazonS3Client(creds, config);
        }

        return new AmazonS3Client(config);
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private string Key(string path, bool allowEmpty = false)
        => PathNormalizer.Join(_rootPrefix, PathNormalizer.Normalize(path, allowEmpty));

    private string DirectoryPrefix(string? directory)
    {
        var prefix = Key(directory ?? string.Empty, allowEmpty: true);
        return prefix.Length > 0 && !prefix.EndsWith('/') ? prefix + "/" : prefix;
    }

    private string StripRoot(string key)
    {
        if (_rootPrefix.Length == 0)
            return key;
        var withSlash = _rootPrefix + "/";
        return key.StartsWith(withSlash, StringComparison.Ordinal) ? key[withSlash.Length..] : key;
    }

    private static bool IsNotFound(AmazonS3Exception ex)
        => ex.StatusCode == HttpStatusCode.NotFound ||
           string.Equals(ex.ErrorCode, "NoSuchKey", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(ex.ErrorCode, "NotFound", StringComparison.OrdinalIgnoreCase);

    private static StorageException Wrap(Exception ex, string operation, string path)
        => ex as StorageException ?? new StorageException($"Unable to {operation} at location: {path}. {ex.Message}", ex);

    /// <summary>
    /// Laravel's error policy: cancellation, traversal and argument errors propagate; otherwise throw when the disk
    /// throws, or report (when enabled) and return <paramref name="fallback"/>.
    /// </summary>
    private T Fail<T>(Exception ex, T fallback, string operation, string path)
    {
        if (ex is OperationCanceledException or StoragePathTraversalException or ArgumentException)
            ExceptionDispatchInfo.Capture(ex).Throw();
        var wrapped = Wrap(ex, operation, path);
        if (_options.Throw)
            throw wrapped;
        if (_options.Report)
            _logger?.LogError(wrapped, "Storage S3 disk '{Disk}' could not {Operation} '{Path}'.", _name, operation, path);
        return fallback;
    }

    /// <summary>Operations Laravel never catches (existence checks, metadata, listings) always throw, wrapped.</summary>
    private static Exception Always(Exception ex, string operation, string path)
        => ex is OperationCanceledException or StoragePathTraversalException or ArgumentException ? ex : Wrap(ex, operation, path);

    /// <summary>
    /// The canned ACL for a write: none unless <see cref="S3DiskOptions.UseAcls"/> is on. Public visibility without
    /// ACL support cannot be honoured, so it fails before anything is written.
    /// </summary>
    private S3CannedACL? AclFor(StorageVisibility visibility)
    {
        if (_options.UseAcls)
            return visibility == StorageVisibility.Public ? S3CannedACL.PublicRead : S3CannedACL.Private;
        if (visibility == StorageVisibility.Public)
            throw new StorageException($"Disk [{_name}] cannot make objects public: canned ACLs are disabled (S3DiskOptions.UseAcls). Grant public reads with a bucket policy instead.");
        return null;
    }

    private Task<GetObjectMetadataResponse> HeadAsync(string key, CancellationToken ct)
        => _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _options.Bucket, Key = key }, ct);

    private static DateTimeOffset LastModifiedOf(DateTime? value)
        => value is { } lm ? new DateTimeOffset(DateTime.SpecifyKind(lm.ToUniversalTime(), DateTimeKind.Utc), TimeSpan.Zero) : DateTimeOffset.UnixEpoch;

    // ------------------------------------------------------------------------------------------------ existence

    public async Task<bool> ExistsAsync(string path, CancellationToken ct = default)
        => await FileExistsAsync(path, ct).ConfigureAwait(false) ||
           await DirectoryExistsAsync(path, ct).ConfigureAwait(false);

    public async Task<bool> MissingAsync(string path, CancellationToken ct = default)
        => !await ExistsAsync(path, ct).ConfigureAwait(false);

    public async Task<bool> FileExistsAsync(string path, CancellationToken ct = default)
    {
        string key;
        try
        {
            key = Key(path);
        }
        catch (StorageKeyTooLongException)
        {
            return false;
        }
        try
        {
            await HeadAsync(key, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
        catch (Exception ex)
        {
            throw Always(ex, "check existence", path);
        }
    }

    public async Task<bool> FileMissingAsync(string path, CancellationToken ct = default)
        => !await FileExistsAsync(path, ct).ConfigureAwait(false);

    public async Task<bool> DirectoryExistsAsync(string path, CancellationToken ct = default)
    {
        string prefix;
        try
        {
            prefix = DirectoryPrefix(path);
        }
        catch (StorageKeyTooLongException)
        {
            return false;
        }
        if (prefix.Length == 0)
            return true;
        try
        {
            var resp = await _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = _options.Bucket,
                Prefix = prefix,
                MaxKeys = 1,
            }, ct).ConfigureAwait(false);
            return (resp.S3Objects?.Count ?? 0) > 0 || (resp.CommonPrefixes?.Count ?? 0) > 0;
        }
        catch (Exception ex)
        {
            throw Always(ex, "check directory existence", path);
        }
    }

    public async Task<bool> DirectoryMissingAsync(string path, CancellationToken ct = default)
        => !await DirectoryExistsAsync(path, ct).ConfigureAwait(false);

    public string Path(string path) => Key(path, allowEmpty: true);

    // ------------------------------------------------------------------------------------------------ reads

    public async Task<byte[]?> GetAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        ct.ThrowIfCancellationRequested();
        try
        {
            using var resp = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _options.Bucket, Key = key }, ct).ConfigureAwait(false);
            return await ReadAllAsync(resp, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail<byte[]?>(ex, null, "read file", path);
        }
    }

    private static async Task<byte[]> ReadAllAsync(GetObjectResponse resp, CancellationToken ct)
    {
        if (resp.ContentLength >= 0 && resp.ContentLength <= Array.MaxLength)
        {
            var bytes = new byte[resp.ContentLength];
            await resp.ResponseStream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            return bytes;
        }
        using var ms = new MemoryStream();
        await StorageHelpers.CopyStreamAsync(resp.ResponseStream, ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public async Task<string?> GetStringAsync(string path, CancellationToken ct = default)
    {
        var bytes = await GetAsync(path, ct).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public async Task<T?> JsonAsync<T>(string path, JsonTypeInfo<T> jsonTypeInfo, CancellationToken ct = default)
        => StorageHelpers.DeserializeJson(await GetAsync(path, ct).ConfigureAwait(false), jsonTypeInfo);

    public async Task<JsonDocument?> JsonAsync(string path, CancellationToken ct = default)
        => StorageHelpers.ParseJson(await GetAsync(path, ct).ConfigureAwait(false));

    public async Task<Stream?> ReadStreamAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        ct.ThrowIfCancellationRequested();
        try
        {
            var resp = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _options.Bucket, Key = key }, ct).ConfigureAwait(false);
            return new OwnedResponseStream(resp);
        }
        catch (Exception ex)
        {
            return Fail<Stream?>(ex, null, "read file", path);
        }
    }

    public async Task<byte[]?> ReadAndDeleteAsync(string path, CancellationToken ct = default)
    {
        var bytes = await GetAsync(path, ct).ConfigureAwait(false);
        if (bytes is not null)
            await DeleteAsync(path, ct).ConfigureAwait(false);
        return bytes;
    }

    /// <summary>
    /// A streaming response bound to one object version: the metadata comes from HEAD, and every byte range is read
    /// with <c>If-Match</c> on that ETag, so an object replaced in between fails the response instead of mixing
    /// versions. The S3 ETag is a strong validator.
    /// </summary>
    public async Task<Response> ResponseAsync(
        string path,
        string? name = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string disposition = "inline",
        CancellationToken ct = default)
    {
        var key = Key(path);
        GetObjectMetadataResponse head;
        try
        {
            head = await HeadAsync(key, ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (IsNotFound(ex))
        {
            return Response.Error("File not found.", 404);
        }
        catch (Exception ex)
        {
            throw Always(ex, "read file", path);
        }

        var lastModified = LastModifiedOf(head.LastModified);
        var objectETag = head.ETag;
        var etag = string.IsNullOrEmpty(objectETag)
            ? StorageResponseBuilder.WeakETag(head.ContentLength, lastModified.ToUnixTimeSeconds(), 0, 0)
            : objectETag.StartsWith('"') ? objectETag : $"\"{objectETag}\"";
        var mime = !string.IsNullOrEmpty(head.Headers.ContentType) ? head.Headers.ContentType : StorageMimeDetector.DetectFromPath(path);
        var displayName = name ?? System.IO.Path.GetFileName(key);

        var meta = new StorageObjectMeta(head.ContentLength, lastModified, mime, etag);
        return StorageResponseBuilder.Build(meta, displayName, disposition, headers, async (body, start, length, token) =>
        {
            var req = new GetObjectRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                ByteRange = new ByteRange(start, start + length - 1),
            };
            if (!string.IsNullOrEmpty(objectETag))
                req.EtagToMatch = objectETag;
            using var resp = await _client.GetObjectAsync(req, token).ConfigureAwait(false);
            await StorageResponseBuilder.CopyExactlyAsync(resp.ResponseStream, body, length, token).ConfigureAwait(false);
        }, time: _time);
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
        var disposition = request.Query("download") is not null ? "attachment" : "inline";
        return ResponseAsync(path, name, headers, disposition, ct);
    }

    // ------------------------------------------------------------------------------------------------ writes

    public async Task<bool> PutAsync(string path, byte[] contents, StorageWriteOptions? options = null, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            var acl = AclFor(options?.Visibility ?? _options.Visibility);
            var contentType = options?.ContentType ?? StorageMimeDetector.Detect(path, contents.AsSpan(0, Math.Min(4096, contents.Length)));
            using var ms = new MemoryStream(contents, writable: false);
            await UploadAsync(key, ms, contentType, acl, options, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "write file", path);
        }
    }

    public Task<bool> PutAsync(string path, string contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => PutAsync(path, Encoding.UTF8.GetBytes(contents), options, ct);

    public Task<bool> PutAsync(string path, Stream contents, StorageWriteOptions? options = null, CancellationToken ct = default)
        => WriteStreamAsync(path, contents, options, ct);

    /// <summary>
    /// Streams to S3: one PutObject when the remaining length is below <see cref="S3DiskOptions.MultipartThresholdBytes"/>
    /// (or, for an unknown length, below one 5 MiB part), otherwise a concurrent multipart upload through pooled
    /// buffers. A seekable stream is rewound first (Flysystem's rewindStream); the caller's stream stays open. A failed
    /// or cancelled multipart upload is aborted once every part in flight has finished with its buffer.
    /// </summary>
    public async Task<bool> WriteStreamAsync(string path, Stream stream, StorageWriteOptions? options = null, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            var acl = AclFor(options?.Visibility ?? _options.Visibility);
            var contentType = options?.ContentType ?? StorageMimeDetector.DetectFromPath(path);
            await UploadAsync(key, stream, contentType, acl, options, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "write file", path);
        }
    }

    /// <summary>The first part size: 5 MiB, or larger when a known length would otherwise exceed 10,000 parts.</summary>
    private static int InitialPartSize(long? length)
    {
        if (length is not { } len)
            return MinPartSize;
        const long mib = 1024 * 1024;
        var needed = (len + MaxParts - 1) / MaxParts;
        needed = (needed + mib - 1) / mib * mib;
        if (needed > MaxBufferedPartSize)
            throw new ArgumentException($"A {len}-byte object exceeds the largest multipart upload LaraNet buffers ({(long)MaxBufferedPartSize * MaxParts} bytes).");
        return (int)Math.Max(MinPartSize, needed);
    }

    /// <summary>For unknown lengths the part size doubles every 1,000 parts (up to 1 GiB), so 10,000 parts reach ~2.6 TiB.</summary>
    private static int NextPartSize(int current, int partNumber, bool knownLength)
        => knownLength || partNumber % 1000 != 0 ? current : Math.Min(current * 2, MaxBufferedPartSize);

    /// <summary>
    /// Chooses between one <c>PutObject</c> and a multipart upload as <c>Aws\S3\ObjectUploader::requiresMultipart</c>
    /// does. A known length goes multipart when it is at least <see cref="S3DiskOptions.MultipartThresholdBytes"/>.
    /// An unknown length is decided by reading one 5 MiB part (<c>MultipartUploader::PART_MIN_SIZE</c>): less than
    /// that is sent with one <c>PutObject</c>, and a full part becomes part 1 of a multipart upload. Only that one
    /// part is ever buffered before deciding.
    /// </summary>
    private async Task UploadAsync(string key, Stream source, string contentType, S3CannedACL? acl, StorageWriteOptions? options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        StorageHelpers.Rewind(source);

        if (source.CanSeek)
        {
            var known = source.Length - source.Position;
            // An empty object stays a single PutObject even with a zero threshold: a multipart upload needs a part.
            if (known < _options.MultipartThresholdBytes || known == 0)
                await PutSingleAsync(key, source, contentType, acl, options, ct).ConfigureAwait(false);
            else
                await UploadMultipartAsync(key, source, known, firstPart: null, contentType, acl, options, ct).ConfigureAwait(false);
            return;
        }

        var first = _pool.Rent(MinPartSize);
        var handedOver = false;
        try
        {
            var filled = await FillAsync(source, first, MinPartSize, ct).ConfigureAwait(false);
            if (filled < MinPartSize)
            {
                using var small = new MemoryStream(first, 0, filled, writable: false);
                await PutSingleAsync(key, small, contentType, acl, options, ct).ConfigureAwait(false);
                return;
            }

            handedOver = true;
            await UploadMultipartAsync(key, source, length: null, firstPart: first, contentType, acl, options, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!handedOver)
                _pool.Return(first);
        }
    }

    /// <summary>
    /// Uploads <paramref name="source"/> in parts, reading it sequentially into pooled buffers while up to
    /// <see cref="S3DiskOptions.MultipartConcurrency"/> parts upload. The buffers held at once (parts in flight plus
    /// the part being read) stay within <see cref="S3DiskOptions.MultipartMaxBufferedBytes"/>, counted by the real
    /// array lengths the pool hands out; when parts grow, fewer are kept in flight, down to one. A buffer goes back to
    /// the pool only after the request that reads it has completed. On any failure or cancellation, reading stops,
    /// the parts in flight are cancelled and awaited, and the upload is aborted. One failure surfaces as itself;
    /// several real failures (not the cancellations they cause) surface as one <see cref="AggregateException"/>,
    /// the failure that stopped the upload first and the other parts' failures after it in part order.
    /// For an unknown length, <paramref name="firstPart"/> holds the 5 MiB already read, and this method takes
    /// ownership of it.
    /// </summary>
    private async Task UploadMultipartAsync(
        string key, Stream source, long? length, byte[]? firstPart, string contentType, S3CannedACL? acl,
        StorageWriteOptions? options, CancellationToken ct)
    {
        var concurrency = _options.MultipartConcurrency;
        var budget = _options.MultipartMaxBufferedBytes;
        var tasks = new List<Task<PartETag>>(concurrency);
        var taskBuffers = new List<byte[]>(concurrency);
        var free = new Stack<byte[]>();
        var completed = new List<PartETag>();
        var pending = firstPart; // read, or being read, and not yet handed to a part request
        long held = firstPart?.Length ?? 0;
        string? uploadId = null;
        using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Waits for one part; its buffer is free again whether the part succeeded or failed.
        async Task HarvestOneAsync()
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            var index = tasks.IndexOf(finished);
            free.Push(taskBuffers[index]);
            tasks.RemoveAt(index);
            taskBuffers.RemoveAt(index);
            completed.Add(await finished.ConfigureAwait(false));
        }

        // A buffer for the next part: a free one that is large enough, or a new one if the budget allows it or no
        // part is in flight; otherwise wait for a part to finish. Part sizes only grow, so a free buffer that is too
        // small is never useful again and goes back to the pool.
        async Task<byte[]> AcquireAsync(int partSize)
        {
            while (true)
            {
                while (free.TryPop(out var candidate))
                {
                    if (candidate.Length >= partSize)
                        return candidate;
                    held -= candidate.Length;
                    _pool.Return(candidate);
                }

                if (tasks.Count == 0 || held + PooledLength(partSize) <= budget)
                {
                    var rented = _pool.Rent(partSize);
                    held += rented.Length;
                    return rented;
                }

                await HarvestOneAsync().ConfigureAwait(false);
            }
        }

        try
        {
            var initReq = new InitiateMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                ContentType = contentType,
            };
            if (acl is not null)
                initReq.CannedACL = acl;
            ApplyHeaders(initReq.Headers, initReq.Metadata, options);
            uploadId = (await _client.InitiateMultipartUploadAsync(initReq, ct).ConfigureAwait(false)).UploadId;

            var partSize = InitialPartSize(length);
            var partNumber = 0;
            while (true)
            {
                int filled;
                if (partNumber == 0 && firstPart is not null)
                {
                    filled = MinPartSize;
                }
                else
                {
                    if (partNumber > 0)
                        partSize = NextPartSize(partSize, partNumber, length is not null);
                    pending = await AcquireAsync(partSize).ConfigureAwait(false);
                    filled = await FillAsync(source, pending, partSize, uploadCts.Token).ConfigureAwait(false);
                    if (filled == 0)
                    {
                        free.Push(pending);
                        pending = null;
                        break;
                    }
                }

                if (partNumber == MaxParts)
                    throw new StorageException($"The upload to '{key}' exceeds {MaxParts} parts.");
                partNumber++;

                while (tasks.Count >= concurrency)
                    await HarvestOneAsync().ConfigureAwait(false);

                tasks.Add(UploadPartAsync(key, uploadId, partNumber, pending!, filled, options, uploadCts));
                taskBuffers.Add(pending!);
                pending = null;

                if (filled < partSize)
                    break;
            }

            while (tasks.Count > 0)
                await HarvestOneAsync().ConfigureAwait(false);

            completed.Sort(static (a, b) => Nullable.Compare(a.PartNumber, b.PartNumber));
            await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                UploadId = uploadId,
                PartETags = completed,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await uploadCts.CancelAsync().ConfigureAwait(false);

            var failures = new List<Exception>();
            if (ex is not OperationCanceledException)
                failures.Add(ex);
            for (var i = 0; i < tasks.Count; i++)
            {
                try
                {
                    await tasks[i].ConfigureAwait(false);
                }
                catch (Exception partEx) when (partEx is not OperationCanceledException)
                {
                    failures.Add(partEx);
                }
                catch (OperationCanceledException)
                {
                    // Cancelled because the upload stopped; the cause is in failures or is the caller's token.
                }
                free.Push(taskBuffers[i]);
            }
            tasks.Clear();
            taskBuffers.Clear();

            var several = failures.Count > 1 && !(ct.IsCancellationRequested && ex is OperationCanceledException);
            var surfaced = several ? new AggregateException(failures)
                : failures.Count == 1 && !(ct.IsCancellationRequested && ex is OperationCanceledException) ? failures[0]
                : ex;
            if (uploadId is not null)
                await AbortAsync(key, uploadId, surfaced).ConfigureAwait(false);
            if (several)
                throw surfaced;
            ExceptionDispatchInfo.Throw(surfaced);
        }
        finally
        {
            if (pending is not null)
                _pool.Return(pending);
            while (free.TryPop(out var buffer))
                _pool.Return(buffer);
        }
    }

    /// <summary>The array length <see cref="ArrayPool{T}.Shared"/> hands out for a part: the next power of two.</summary>
    private static long PooledLength(int partSize) => (long)BitOperations.RoundUpToPowerOf2((uint)partSize);

    private async Task<PartETag> UploadPartAsync(
        string key, string uploadId, int partNumber, byte[] buffer, int count, StorageWriteOptions? options,
        CancellationTokenSource uploadCts)
    {
        try
        {
            using var chunk = new MemoryStream(buffer, 0, count, writable: false);
            var request = new UploadPartRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                UploadId = uploadId,
                PartNumber = partNumber,
                InputStream = chunk,
                PartSize = count,
            };
            ApplyPartHeaders(request, options);
            var uploaded = await _client.UploadPartAsync(request, uploadCts.Token).ConfigureAwait(false);
            return new PartETag(partNumber, uploaded.ETag);
        }
        catch
        {
            // Stop the reader and the other parts at once; the caller awaits every part before reusing buffers.
            await uploadCts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<int> FillAsync(Stream source, byte[] buffer, int size, CancellationToken ct)
    {
        var filled = 0;
        while (filled < size)
        {
            var n = await source.ReadAsync(buffer.AsMemory(filled, size - filled), ct).ConfigureAwait(false);
            if (n == 0)
                break;
            filled += n;
        }
        return filled;
    }

    /// <summary>Aborts a multipart upload with its own bounded timeout; a failed abort is logged, never hidden.</summary>
    private async Task AbortAsync(string key, string uploadId, Exception cause)
    {
        using var timeout = new CancellationTokenSource(AbortTimeout);
        try
        {
            await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                UploadId = uploadId,
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception abortError)
        {
            _logger?.LogError(abortError, "Storage S3 disk '{Disk}' could not abort multipart upload {UploadId} for '{Key}' after: {Cause}", _name, uploadId, key, cause.Message);
            cause.Data["LaraNet.Storage.AbortFailure"] = abortError.Message;
        }
    }

    private async Task PutSingleAsync(string key, Stream body, string contentType, S3CannedACL? acl, StorageWriteOptions? options, CancellationToken ct)
    {
        var req = new PutObjectRequest
        {
            BucketName = _options.Bucket,
            Key = key,
            InputStream = body,
            AutoCloseStream = false,
            ContentType = contentType,
        };
        if (acl is not null)
            req.CannedACL = acl;
        ApplyHeaders(req.Headers, req.Metadata, options);
        await _client.PutObjectAsync(req, ct).ConfigureAwait(false);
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
            return Fail<string?>(ex, null, "write file", target);
        }
        await using (stream.ConfigureAwait(false))
            return await WriteStreamAsync(target, stream, options, ct).ConfigureAwait(false) ? target : null;
    }

    public Task<bool> PrependAsync(string path, string data, string separator = "\n", CancellationToken ct = default)
        => ConcatenateAsync(path, data, separator, append: false, ct);

    public Task<bool> AppendAsync(string path, string data, string separator = "\n", CancellationToken ct = default)
        => ConcatenateAsync(path, data, separator, append: true, ct);

    /// <summary>
    /// Laravel's append/prepend, byte for byte: the existing object is read with its ETag and the result is written
    /// with <c>If-Match</c> (or <c>If-None-Match: *</c> when there was none), so a concurrent writer makes this call
    /// fail rather than lose an update. A read failure never turns into an overwrite.
    /// </summary>
    private async Task<bool> ConcatenateAsync(string path, string data, string separator, bool append, CancellationToken ct)
    {
        var key = Key(path);
        var operation = append ? "append to file" : "prepend to file";
        try
        {
            ct.ThrowIfCancellationRequested();
            var acl = AclFor(_options.Visibility);
            byte[]? existing = null;
            string? etag = null;
            try
            {
                using var resp = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _options.Bucket, Key = key }, ct).ConfigureAwait(false);
                etag = resp.ETag;
                existing = await ReadAllAsync(resp, ct).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (IsNotFound(ex))
            {
            }

            var dataBytes = Encoding.UTF8.GetBytes(data);
            byte[] body;
            if (existing is null)
            {
                body = dataBytes;
            }
            else
            {
                var sep = Encoding.UTF8.GetBytes(separator);
                body = append ? [.. existing, .. sep, .. dataBytes] : [.. dataBytes, .. sep, .. existing];
            }

            using var ms = new MemoryStream(body, writable: false);
            var req = new PutObjectRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                InputStream = ms,
                AutoCloseStream = false,
                ContentType = StorageMimeDetector.Detect(path, body.AsSpan(0, Math.Min(4096, body.Length))),
            };
            if (acl is not null)
                req.CannedACL = acl;
            if (etag is not null)
                req.IfMatch = etag;
            else
                req.IfNoneMatch = "*";
            ApplyHeaders(req.Headers, req.Metadata, null);
            await _client.PutObjectAsync(req, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, operation, path);
        }
    }

    public async Task<bool> DeleteAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _options.Bucket, Key = key }, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "delete file", path);
        }
    }

    public async Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var keys = paths.Select(p => new KeyVersion { Key = Key(p) }).ToList();
        if (keys.Count == 0)
            return true;
        try
        {
            for (var i = 0; i < keys.Count; i += 1000)
                await DeleteKeysAsync(keys.GetRange(i, Math.Min(1000, keys.Count - i)), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "delete file", $"{keys.Count} paths");
        }
    }

    private async Task DeleteKeysAsync(List<KeyVersion> keys, CancellationToken ct)
    {
        var resp = await _client.DeleteObjectsAsync(new DeleteObjectsRequest
        {
            BucketName = _options.Bucket,
            Objects = keys,
        }, ct).ConfigureAwait(false);
        if (resp.DeleteErrors is { Count: > 0 } errors)
            throw new StorageException($"S3 refused to delete {errors.Count} object(s), first '{errors[0].Key}': {errors[0].Code} {errors[0].Message}");
    }

    /// <summary>
    /// Server-side copy. Objects above <see cref="SingleCopyLimit"/> are copied part by part; every part is bound to
    /// the source ETag read up front. Visibility is retained only when ACLs are enabled.
    /// </summary>
    public async Task<bool> CopyAsync(string from, string to, CancellationToken ct = default)
    {
        var srcKey = Key(from);
        var dstKey = Key(to);
        try
        {
            ct.ThrowIfCancellationRequested();
            S3CannedACL? acl = null;
            if (_options.UseAcls)
            {
                var visibility = _options.RetainVisibility ? await GetVisibilityAsync(from, ct).ConfigureAwait(false) : _options.Visibility;
                acl = AclFor(visibility);
            }
            else if (!_options.RetainVisibility)
            {
                acl = AclFor(_options.Visibility);
            }

            var head = await HeadAsync(srcKey, ct).ConfigureAwait(false);
            if (head.ContentLength <= SingleCopyLimit)
            {
                var req = new CopyObjectRequest
                {
                    SourceBucket = _options.Bucket,
                    SourceKey = srcKey,
                    DestinationBucket = _options.Bucket,
                    DestinationKey = dstKey,
                };
                if (!string.IsNullOrEmpty(head.ETag))
                    req.ETagToMatch = head.ETag;
                if (acl is not null)
                    req.CannedACL = acl;
                await _client.CopyObjectAsync(req, ct).ConfigureAwait(false);
            }
            else
            {
                await CopyMultipartAsync(srcKey, dstKey, head, acl, ct).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "copy file", $"{from} -> {to}");
        }
    }

    private async Task CopyMultipartAsync(string srcKey, string dstKey, GetObjectMetadataResponse head, S3CannedACL? acl, CancellationToken ct)
    {
        var init = new InitiateMultipartUploadRequest
        {
            BucketName = _options.Bucket,
            Key = dstKey,
            ContentType = head.Headers.ContentType,
        };
        if (acl is not null)
            init.CannedACL = acl;
        if (!string.IsNullOrEmpty(head.Headers.CacheControl))
            init.Headers.CacheControl = head.Headers.CacheControl;
        if (!string.IsNullOrEmpty(head.Headers.ContentDisposition))
            init.Headers.ContentDisposition = head.Headers.ContentDisposition;
        if (!string.IsNullOrEmpty(head.Headers.ContentEncoding))
            init.Headers.ContentEncoding = head.Headers.ContentEncoding;
        foreach (var metaKey in head.Metadata.Keys)
            init.Metadata[metaKey] = head.Metadata[metaKey];

        var uploadId = (await _client.InitiateMultipartUploadAsync(init, ct).ConfigureAwait(false)).UploadId;
        try
        {
            var size = head.ContentLength;
            var partSize = Math.Max(MinPartSize, Math.Min(SingleCopyLimit, 512L * 1024 * 1024));
            partSize = Math.Max(partSize, (size + MaxParts - 1) / MaxParts);
            var parts = new List<PartETag>();
            var number = 1;
            for (long offset = 0; offset < size; offset += partSize, number++)
            {
                var req = new CopyPartRequest
                {
                    SourceBucket = _options.Bucket,
                    SourceKey = srcKey,
                    DestinationBucket = _options.Bucket,
                    DestinationKey = dstKey,
                    UploadId = uploadId,
                    PartNumber = number,
                    FirstByte = offset,
                    LastByte = Math.Min(offset + partSize, size) - 1,
                };
                if (!string.IsNullOrEmpty(head.ETag))
                    req.ETagToMatch = [head.ETag];
                var resp = await _client.CopyPartAsync(req, ct).ConfigureAwait(false);
                parts.Add(new PartETag(number, resp.ETag));
            }
            await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = _options.Bucket,
                Key = dstKey,
                UploadId = uploadId,
                PartETags = parts,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await AbortAsync(dstKey, uploadId, ex).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> MoveAsync(string from, string to, CancellationToken ct = default)
    {
        if (!await CopyAsync(from, to, ct).ConfigureAwait(false))
            return false;
        return await DeleteAsync(from, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------ metadata

    /// <summary>The object's ACL read as visibility; a missing object throws whatever <c>Throw</c> says, as in Laravel.</summary>
    public async Task<StorageVisibility> GetVisibilityAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            var acl = await _client.GetObjectAclAsync(new GetObjectAclRequest { BucketName = _options.Bucket, Key = key }, ct).ConfigureAwait(false);
            foreach (var grant in acl.Grants ?? [])
            {
                if (string.Equals(grant.Grantee?.URI, AllUsersGroupUri, StringComparison.Ordinal) &&
                    (grant.Permission == S3Permission.READ || grant.Permission == S3Permission.FULL_CONTROL))
                    return StorageVisibility.Public;
            }
            return StorageVisibility.Private;
        }
        catch (Exception ex)
        {
            throw Always(ex, "retrieve the visibility", path);
        }
    }

    /// <summary>Sets a canned ACL. Without <see cref="S3DiskOptions.UseAcls"/> visibility is unsupported and the call fails.</summary>
    public async Task<bool> SetVisibilityAsync(string path, StorageVisibility visibility, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            if (!_options.UseAcls)
                throw new StorageException($"Disk [{_name}] does not manage visibility: canned ACLs are disabled (S3DiskOptions.UseAcls).");
            await _client.PutObjectAclAsync(new PutObjectAclRequest
            {
                BucketName = _options.Bucket,
                Key = key,
                ACL = AclFor(visibility),
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "set visibility", path);
        }
    }

    /// <summary>The size in bytes; a missing object throws (UnableToRetrieveMetadata) whatever <c>Throw</c> says.</summary>
    public async Task<long> SizeAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            return (await HeadAsync(key, ct).ConfigureAwait(false)).ContentLength;
        }
        catch (Exception ex)
        {
            throw Always(ex, "retrieve the file_size", path);
        }
    }

    public async Task<long> LastModifiedAsync(string path, CancellationToken ct = default)
        => (await LastModifiedUtcAsync(path, ct).ConfigureAwait(false)).ToUnixTimeSeconds();

    public async Task<DateTimeOffset> LastModifiedUtcAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            return LastModifiedOf((await HeadAsync(key, ct).ConfigureAwait(false)).LastModified);
        }
        catch (Exception ex)
        {
            throw Always(ex, "retrieve the last_modified", path);
        }
    }

    public async Task<string?> MimeTypeAsync(string path, CancellationToken ct = default)
    {
        var key = Key(path);
        try
        {
            var meta = await HeadAsync(key, ct).ConfigureAwait(false);
            return string.IsNullOrEmpty(meta.Headers.ContentType) ? StorageMimeDetector.DetectFromPath(path) : meta.Headers.ContentType;
        }
        catch (Exception ex)
        {
            return Fail<string?>(ex, null, "retrieve the mime_type", path);
        }
    }

    /// <summary>
    /// Flysystem's S3 checksum: md5 (the default) is the object's ETag without quotes, which for multipart uploads is
    /// the "md5-of-parts-N" form, not an MD5 of the bytes. Any other algorithm hashes the streamed bytes.
    /// </summary>
    public async Task<string?> ChecksumAsync(string path, string? algorithm = null, CancellationToken ct = default)
    {
        var algo = StorageHelpers.ValidateChecksumAlgorithm(algorithm);
        var key = Key(path);
        try
        {
            if (algo == "md5")
                return (await HeadAsync(key, ct).ConfigureAwait(false)).ETag?.Trim('"');
            using var resp = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _options.Bucket, Key = key }, ct).ConfigureAwait(false);
            return await StorageHelpers.ComputeChecksumAsync(resp.ResponseStream, algo, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return Fail<string?>(ex, null, "retrieve the checksum", path);
        }
    }

    // ------------------------------------------------------------------------------------------------ URLs

    /// <summary>
    /// The public URL. A configured <c>Url</c> is concatenated with the key as given (Laravel's concatPathToUrl;
    /// encode unsafe names yourself). Otherwise the key is percent-encoded per segment onto the endpoint, keeping the
    /// endpoint's base path, in path or virtual-hosted style.
    /// </summary>
    public string Url(string path)
    {
        var key = Key(path, allowEmpty: true);
        if (!string.IsNullOrEmpty(_options.Url))
            return _options.Url.TrimEnd('/') + "/" + key;

        var encoded = EncodeKey(key);
        if (!string.IsNullOrEmpty(_options.Endpoint))
        {
            var ep = new Uri(_options.Endpoint);
            var basePath = ep.AbsolutePath.TrimEnd('/');
            var port = ep.IsDefaultPort ? string.Empty : ":" + ep.Port.ToString(CultureInfo.InvariantCulture);
            return _options.UsePathStyleEndpoint
                ? $"{ep.Scheme}://{ep.Host}{port}{basePath}/{_options.Bucket}/{encoded}"
                : $"{ep.Scheme}://{_options.Bucket}.{ep.Host}{port}{basePath}/{encoded}";
        }

        var region = string.IsNullOrEmpty(_options.Region) ? "us-east-1" : _options.Region;
        return _options.UsePathStyleEndpoint
            ? $"https://s3.{region}.amazonaws.com/{_options.Bucket}/{encoded}"
            : $"https://{_options.Bucket}.s3.{region}.amazonaws.com/{encoded}";
    }

    private static string EncodeKey(string key)
        => string.Join('/', key.Split('/').Select(Uri.EscapeDataString));

    private void ValidateLifetime(DateTimeOffset expiration)
    {
        var seconds = (expiration - _time.GetUtcNow()).TotalSeconds;
        if (seconds < 1 || seconds > MaxPresignSeconds)
            throw new ArgumentOutOfRangeException(nameof(expiration), expiration,
                "A presigned S3 URL must expire between 1 second and 7 days from now (SigV4).");
    }

    private bool SignsForAlias => !string.IsNullOrEmpty(_options.TemporaryUrl) && _options.UsePathStyleEndpoint;

    /// <summary>
    /// With a <c>TemporaryUrl</c> base and path-style addressing, URLs are signed by a client whose endpoint is that
    /// base, so the Host the signature covers is the one the browser sends.
    /// </summary>
    private IAmazonS3 PresignClient
    {
        get
        {
            if (!SignsForAlias)
                return _client;
            lock (_presignLock)
                return _presignClient ??= CreateClient(_options, _options.TemporaryUrl);
        }
    }

    private Protocol ProtocolFor()
    {
        var baseUrl = SignsForAlias ? _options.TemporaryUrl : _options.Endpoint;
        return !string.IsNullOrEmpty(baseUrl) && baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS;
    }

    private string Presign(GetPreSignedUrlRequest req)
    {
        var url = PresignClient.GetPreSignedURL(req);
        if (!url.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", StringComparison.Ordinal))
            throw new InvalidOperationException("The S3 client produced a presigned URL that is not SigV4; refusing to return it.");
        if (!string.IsNullOrEmpty(_options.TemporaryUrl) && !SignsForAlias)
            url = ReplaceAuthority(url, _options.TemporaryUrl);
        return url;
    }

    /// <summary>
    /// A presigned GET. <paramref name="options"/> accepts the response overrides
    /// <c>ResponseContentType</c>, <c>ResponseContentDisposition</c>, <c>ResponseCacheControl</c>,
    /// <c>ResponseContentEncoding</c>, <c>ResponseContentLanguage</c> and <c>ResponseExpires</c>; anything else is refused.
    /// </summary>
    public string TemporaryUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null)
    {
        var clean = PathNormalizer.Normalize(path);
        if (_temporaryUrlCallback is not null)
            return _temporaryUrlCallback(clean, expiration, options);

        ValidateLifetime(expiration);
        var req = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = Key(clean),
            Verb = HttpVerb.GET,
            Expires = expiration.UtcDateTime,
            Protocol = ProtocolFor(),
        };

        foreach (var (name, value) in options ?? new Dictionary<string, string>())
        {
            var overrides = req.ResponseHeaderOverrides;
            switch (name)
            {
                case "ResponseContentDisposition": overrides.ContentDisposition = value; break;
                case "ResponseContentType": overrides.ContentType = value; break;
                case "ResponseCacheControl": overrides.CacheControl = value; break;
                case "ResponseContentEncoding": overrides.ContentEncoding = value; break;
                case "ResponseContentLanguage": overrides.ContentLanguage = value; break;
                case "ResponseExpires": overrides.Expires = value; break;
                default:
                    throw new ArgumentException($"Unsupported S3 temporary URL option '{name}'.", nameof(options));
            }
        }

        return Presign(req);
    }

    /// <summary>
    /// A presigned PUT. Every supported option (<c>Content-Type</c>, <c>Content-Length</c>, <c>Cache-Control</c>,
    /// <c>Content-Disposition</c>, <c>Content-Encoding</c>, <c>x-amz-meta-*</c>) is a signed header and is returned in
    /// <see cref="TemporaryUploadUrl.Headers"/>, which the client must send unchanged. Constraints a PUT cannot enforce,
    /// such as a length range, are refused.
    /// </summary>
    public TemporaryUploadUrl TemporaryUploadUrl(string path, DateTimeOffset expiration, IReadOnlyDictionary<string, string>? options = null)
    {
        var clean = PathNormalizer.Normalize(path);
        if (_temporaryUploadUrlCallback is not null)
            return _temporaryUploadUrlCallback(clean, expiration, options);

        ValidateLifetime(expiration);
        var req = new GetPreSignedUrlRequest
        {
            BucketName = _options.Bucket,
            Key = Key(clean),
            Verb = HttpVerb.PUT,
            Expires = expiration.UtcDateTime,
            Protocol = ProtocolFor(),
        };

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawName, value) in options ?? new Dictionary<string, string>())
        {
            var name = rawName switch
            {
                "ContentType" => "Content-Type",
                "ContentLength" => "Content-Length",
                "CacheControl" => "Cache-Control",
                "ContentDisposition" => "Content-Disposition",
                "ContentEncoding" => "Content-Encoding",
                _ => rawName,
            };
            var known = UploadOptionNames.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (known is null && !name.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Unsupported S3 temporary upload URL option '{rawName}': it cannot be bound into a presigned PUT.", nameof(options));
            switch (known)
            {
                case "Content-Type":
                    req.ContentType = value;
                    break;
                case "Content-Length":
                    if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length > 5L * 1024 * 1024 * 1024)
                        throw new ArgumentException($"Content-Length must be a whole number of bytes up to 5 GiB, not '{value}'.", nameof(options));
                    req.Headers["Content-Length"] = length.ToString(CultureInfo.InvariantCulture);
                    break;
                case "Cache-Control":
                    req.Headers.CacheControl = value;
                    break;
                case "Content-Disposition":
                    req.Headers.ContentDisposition = value;
                    break;
                case "Content-Encoding":
                    req.Headers.ContentEncoding = value;
                    break;
                default:
                    req.Headers[name.ToLowerInvariant()] = value;
                    break;
            }
            headers[known ?? name.ToLowerInvariant()] = value;
        }

        var url = Presign(req);
        var signed = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["X-Amz-SignedHeaders"] ?? string.Empty;
        foreach (var header in headers.Keys)
        {
            if (!signed.Split(';').Contains(header.ToLowerInvariant()))
                throw new InvalidOperationException($"The S3 client did not sign the '{header}' header; refusing an upload URL that would not enforce it.");
        }
        var uri = new Uri(url);
        headers["Host"] = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        return new TemporaryUploadUrl(url, headers);
    }

    public void BuildTemporaryUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, string> callback)
        => _temporaryUrlCallback = callback ?? throw new ArgumentNullException(nameof(callback));

    public void BuildTemporaryUploadUrlsUsing(Func<string, DateTimeOffset, IReadOnlyDictionary<string, string>?, TemporaryUploadUrl> callback)
        => _temporaryUploadUrlCallback = callback ?? throw new ArgumentNullException(nameof(callback));

    /// <summary>
    /// Laravel's temporary_url replacement for virtual-hosted addressing: the signed URL's scheme, host and port are
    /// swapped for the configured base. The signature still covers the original Host, so the base must be a proxy
    /// that restores it (see docs/parity/storage.md).
    /// </summary>
    private static string ReplaceAuthority(string url, string baseUrl)
    {
        var src = new Uri(url);
        var replacement = new Uri(baseUrl);
        return new UriBuilder(src)
        {
            Scheme = replacement.Scheme,
            Host = replacement.Host,
            Port = replacement.IsDefaultPort ? -1 : replacement.Port,
        }.Uri.AbsoluteUri;
    }

    // ------------------------------------------------------------------------------------------------ listings

    private async IAsyncEnumerable<ListObjectsV2Response> ListPagesAsync(string prefix, string? delimiter, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? continuation = null;
        do
        {
            ListObjectsV2Response resp;
            try
            {
                resp = await _client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = _options.Bucket,
                    Prefix = prefix,
                    Delimiter = delimiter,
                    MaxKeys = ListPageSize,
                    ContinuationToken = continuation,
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw Always(ex, "list contents", prefix);
            }
            yield return resp;
            continuation = resp.IsTruncated == true ? resp.NextContinuationToken : null;
        } while (continuation is not null);
    }

    /// <summary>Files under a directory, ordinal-sorted. Directory markers (keys ending in "/") are not files.</summary>
    public async Task<IReadOnlyList<string>> FilesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default)
    {
        var prefix = DirectoryPrefix(directory);
        var results = new List<string>();
        await foreach (var page in ListPagesAsync(prefix, recursive ? null : "/", ct).ConfigureAwait(false))
        {
            foreach (var obj in page.S3Objects ?? [])
            {
                if (!obj.Key.EndsWith('/'))
                    results.Add(StripRoot(obj.Key));
            }
        }
        results.Sort(StringComparer.Ordinal);
        return results;
    }

    public Task<IReadOnlyList<string>> AllFilesAsync(string? directory = null, CancellationToken ct = default)
        => FilesAsync(directory, recursive: true, ct);

    /// <summary>Directories, including empty ones made by <see cref="MakeDirectoryAsync"/> (a "dir/" marker object).</summary>
    public async Task<IReadOnlyList<string>> DirectoriesAsync(string? directory = null, bool recursive = false, CancellationToken ct = default)
    {
        var prefix = DirectoryPrefix(directory);
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (!recursive)
        {
            await foreach (var page in ListPagesAsync(prefix, "/", ct).ConfigureAwait(false))
            {
                foreach (var cp in page.CommonPrefixes ?? [])
                {
                    var trimmed = StripRoot(cp.TrimEnd('/'));
                    if (trimmed.Length > 0)
                        set.Add(trimmed);
                }
            }
            return [.. set];
        }

        var self = StripRoot(prefix.TrimEnd('/'));
        await foreach (var page in ListPagesAsync(prefix, null, ct).ConfigureAwait(false))
        {
            foreach (var obj in page.S3Objects ?? [])
            {
                var rel = StripRoot(obj.Key);
                var dir = rel.EndsWith('/') ? rel.TrimEnd('/') : rel;
                if (!rel.EndsWith('/'))
                {
                    var slash = dir.LastIndexOf('/');
                    dir = slash < 0 ? string.Empty : dir[..slash];
                }
                while (dir.Length > self.Length && dir.Length > 0)
                {
                    set.Add(dir);
                    var slash = dir.LastIndexOf('/');
                    dir = slash < 0 ? string.Empty : dir[..slash];
                }
            }
        }
        return [.. set];
    }

    public Task<IReadOnlyList<string>> AllDirectoriesAsync(string? directory = null, CancellationToken ct = default)
        => DirectoriesAsync(directory, recursive: true, ct);

    /// <summary>Flysystem's createDirectory on S3: an empty "dir/" marker object, so the directory lists while empty.</summary>
    public async Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default)
    {
        var prefix = DirectoryPrefix(path);
        if (prefix.Length == 0)
            return true;
        try
        {
            var acl = AclFor(_options.Visibility);
            using var empty = new MemoryStream([], writable: false);
            await PutSingleAsync(prefix, empty, "application/x-directory", acl, null, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "create directory", path);
        }
    }

    public async Task<bool> DeleteDirectoryAsync(string directory, CancellationToken ct = default)
    {
        var prefix = DirectoryPrefix(directory);
        try
        {
            await foreach (var page in ListPagesAsync(prefix, null, ct).ConfigureAwait(false))
            {
                if (page.S3Objects is { Count: > 0 } objects)
                    await DeleteKeysAsync(objects.Select(o => new KeyVersion { Key = o.Key }).ToList(), ct).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex)
        {
            return Fail(ex, false, "delete directory", directory);
        }
    }

    // ------------------------------------------------------------------------------------------------ headers

    private void ApplyHeaders(HeadersCollection headers, MetadataCollection metadata, StorageWriteOptions? options)
    {
        ApplyHeaderDictionary(headers, metadata, _options.DefaultHeaders);
        if (options?.Headers is not null)
            ApplyHeaderDictionary(headers, metadata, options.Headers);
    }

    /// <summary>
    /// The per-request headers S3 needs on every part, as <c>Aws\S3\MultipartUploader::createPart</c> copies every
    /// <c>params</c> entry onto each <c>UploadPart</c>: SSE-C (S3 rejects a part of an SSE-C upload without the key),
    /// requester pays and the expected bucket owner. Object headers and metadata belong to the initiate request only.
    /// </summary>
    private void ApplyPartHeaders(UploadPartRequest request, StorageWriteOptions? options)
    {
        ApplyPartHeaderDictionary(request, _options.DefaultHeaders);
        if (options?.Headers is not null)
            ApplyPartHeaderDictionary(request, options.Headers);
    }

    private static void ApplyPartHeaderDictionary(UploadPartRequest request, IReadOnlyDictionary<string, string> dict)
    {
        foreach (var (k, v) in dict)
        {
            if (string.Equals(k, "x-amz-server-side-encryption-customer-algorithm", StringComparison.OrdinalIgnoreCase))
                request.ServerSideEncryptionCustomerMethod = ServerSideEncryptionCustomerMethod.FindValue(v);
            else if (string.Equals(k, "x-amz-server-side-encryption-customer-key", StringComparison.OrdinalIgnoreCase))
                request.ServerSideEncryptionCustomerProvidedKey = v;
            else if (string.Equals(k, "x-amz-server-side-encryption-customer-key-MD5", StringComparison.OrdinalIgnoreCase))
                request.ServerSideEncryptionCustomerProvidedKeyMD5 = v;
            else if (string.Equals(k, "x-amz-request-payer", StringComparison.OrdinalIgnoreCase))
                request.RequestPayer = RequestPayer.FindValue(v);
            else if (string.Equals(k, "x-amz-expected-bucket-owner", StringComparison.OrdinalIgnoreCase))
                request.ExpectedBucketOwner = v;
        }
    }

    private static void ApplyHeaderDictionary(HeadersCollection headers, MetadataCollection metadata, IReadOnlyDictionary<string, string> dict)
    {
        foreach (var (k, v) in dict)
        {
            if (k.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
                metadata[k["x-amz-meta-".Length..]] = v;
            else if (string.Equals(k, "Cache-Control", StringComparison.OrdinalIgnoreCase))
                headers.CacheControl = v;
            else if (string.Equals(k, "Content-Disposition", StringComparison.OrdinalIgnoreCase))
                headers.ContentDisposition = v;
            else if (string.Equals(k, "Content-Encoding", StringComparison.OrdinalIgnoreCase))
                headers.ContentEncoding = v;
            else
                headers[k] = v;
        }
    }

    /// <summary>Streams a <c>GetObjectResponse</c> body and disposes the response, exactly once, on close.</summary>
    private sealed class OwnedResponseStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;
        private int _disposed;

        public override bool CanRead => _disposed == 0 && _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _inner.Dispose();
                }
                finally
                {
                    response.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
