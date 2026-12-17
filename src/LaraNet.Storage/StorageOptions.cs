namespace LaraNet.Storage;

/// <summary>Unix permissions applied by the local disk driver (defaults match Flysystem/Laravel: 0644/0600 for files, 0755/0700 for directories).</summary>
public sealed class LocalPermissions
{
    public UnixFileMode FilePublic { get; set; } =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead; // 0644

    public UnixFileMode FilePrivate { get; set; } =
        UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600

    public UnixFileMode DirectoryPublic { get; set; } =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute; // 0755

    public UnixFileMode DirectoryPrivate { get; set; } =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute; // 0700
}

/// <summary>Base configuration for a storage disk, matching Laravel's <c>config/filesystems.php</c>.</summary>
public abstract class DiskOptions
{
    public abstract string Driver { get; }

    /// <summary>Base public URL returned by <see cref="IStorageDisk.Url"/>.</summary>
    public string? Url { get; set; }

    private StorageVisibility? _visibility;
    private bool? _throw;

    /// <summary>Default visibility for newly written files (private unless set; a scoped disk inherits its parent's).</summary>
    public StorageVisibility Visibility
    {
        get => _visibility ?? StorageVisibility.Private;
        set => _visibility = value;
    }

    /// <summary>Whether I/O errors throw <see cref="StorageException"/> instead of returning false/null (Laravel's <c>throw</c>, default false; a scoped disk inherits its parent's).</summary>
    public bool Throw
    {
        get => _throw ?? false;
        set => _throw = value;
    }

    /// <summary>True when <see cref="Visibility"/> was set explicitly (Laravel's <c>isset($config['visibility'])</c>).</summary>
    internal bool VisibilityIsSet => _visibility.HasValue;

    /// <summary>True when <see cref="Throw"/> was set explicitly (Laravel's <c>isset($config['throw'])</c>).</summary>
    internal bool ThrowIsSet => _throw.HasValue;

    /// <summary>Whether I/O errors are logged to <see cref="Microsoft.Extensions.Logging.ILogger"/> (Laravel's <c>report</c>).</summary>
    public bool Report { get; set; }

    /// <summary>Wraps the disk in a read-only adapter (Laravel's <c>read-only</c>).</summary>
    public bool ReadOnly { get; set; }

    /// <summary>Optional path prefix applied to every operation on this disk (Laravel's <c>prefix</c>).</summary>
    public string? Prefix { get; set; }

    /// <summary>Whether copy/move retains the source object's visibility (Laravel's <c>retain_visibility</c>, default true).</summary>
    public bool RetainVisibility { get; set; } = true;
}

/// <summary>Configuration for the <c>local</c> (and <c>public</c>) filesystem driver.</summary>
public sealed class LocalDiskOptions : DiskOptions
{
    public override string Driver => "local";

    /// <summary>Directory on disk that acts as the root of this storage disk.</summary>
    public string Root { get; set; } = "storage/app/private";

    /// <summary>
    /// When true, signed temporary URLs for this disk are served (Laravel's <c>serve</c>). This takes effect only for a
    /// disk registered in <c>AddStorage(...)</c>: there the served disks, their prefixes and these options instances are
    /// frozen. Every such disk has a unique, non-overlapping prefix, only it can sign under that prefix, and the
    /// signature covers the prefix and the exact key. A disk added to <see cref="StorageOptions"/> later, built with
    /// the <c>LocalDisk</c> constructor or by a custom driver, or a disk registered with <c>Serve = false</c>, is never served and
    /// cannot create temporary URLs (unless a callback is registered with BuildTemporaryUrlsUsing). Changing
    /// <see cref="ServeRoutePrefix"/> after <c>AddStorage</c> changes neither the prefix the disk signs under nor what
    /// is served; setting this to false later stops new URLs but does not unregister the disk.
    /// </summary>
    public bool Serve { get; set; }

    /// <summary>Kept for source compatibility; serving no longer uses named routes, so the value is ignored.</summary>
    [Obsolete("Signed storage URLs are served by one handler keyed by each disk's unique URL prefix; the route name is not used.")]
    public string? ServeRouteName { get; set; }

    /// <summary>
    /// URL path prefix served for this disk: <see cref="ServeRoutePrefix"/>, else the path of <see cref="DiskOptions.Url"/>,
    /// else <c>/storage</c> (Laravel's serveFiles). Two served disks may not share or nest prefixes; AddStorage refuses it.
    /// Read once, by AddStorage: a later change has no effect.
    /// </summary>
    public string? ServeRoutePrefix { get; set; }

    /// <summary>The longest lifetime a temporary URL may have (default 7 days, the S3 SigV4 limit).</summary>
    public TimeSpan MaxTemporaryUrlLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Default visibility for newly created directories.</summary>
    public StorageVisibility? DirectoryVisibility { get; set; }

    /// <summary>Unix file and directory permission modes.</summary>
    public LocalPermissions Permissions { get; set; } = new();
}

/// <summary>Configuration for the <c>s3</c> driver (AWS S3, MinIO, R2, DigitalOcean Spaces, etc.).</summary>
public sealed class S3DiskOptions : DiskOptions
{
    public override string Driver => "s3";

    public string? Key { get; set; }

    public string? Secret { get; set; }

    public string? Token { get; set; }

    public string Region { get; set; } = "us-east-1";

    public string Bucket { get; set; } = string.Empty;

    /// <summary>Custom S3-compatible endpoint (e.g. <c>http://127.0.0.1:19700</c> for MinIO).</summary>
    public string? Endpoint { get; set; }

    /// <summary>Use path-style URLs (<c>endpoint/bucket/key</c>) instead of virtual-hosted style.</summary>
    public bool UsePathStyleEndpoint { get; set; }

    /// <summary>Optional key prefix inside the bucket (Laravel's <c>root</c>).</summary>
    public string? Root { get; set; }

    /// <summary>Optional base URL to replace the endpoint host in generated temporary URLs (Laravel's <c>temporary_url</c>).</summary>
    public string? TemporaryUrl { get; set; }

    /// <summary>Default headers applied to S3 writes (e.g. <c>Cache-Control</c>, <c>Server-Side-Encryption</c>).</summary>
    public Dictionary<string, string> DefaultHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sends canned ACLs (<c>public-read</c>/<c>private</c>) on writes and copies and reads them for visibility.
    /// Off by default: buckets with Object Ownership "bucket owner enforced" (the AWS default) reject ACLs, so
    /// visibility then comes from bucket policy and <c>Public</c> writes or SetVisibility(Public) fail visibly.
    /// </summary>
    public bool UseAcls { get; set; }

    /// <summary>
    /// Size in bytes from which a stream of known length is uploaded in parts; a smaller one is sent with a single
    /// <c>PutObject</c>. Defaults to 16 MiB, Laravel's value through Flysystem and the AWS PHP SDK
    /// (<c>Aws\S3\ObjectUploader::DEFAULT_MULTIPART_THRESHOLD</c> = 16,777,216, compared with <c>&gt;=</c>).
    /// A stream of unknown length ignores the threshold, as <c>ObjectUploader::requiresMultipart</c> does: LaraNet
    /// reads one 5 MiB part, sends less than that with a single <c>PutObject</c>, and uploads 5 MiB or more in parts.
    /// </summary>
    public long MultipartThresholdBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>
    /// Maximum number of multipart <c>UploadPart</c> requests in flight at once. Defaults to 3, the AWS PHP SDK's
    /// <c>Aws\S3\ObjectUploader::$defaults['concurrency']</c>. <see cref="MultipartMaxBufferedBytes"/> can lower
    /// the number actually in flight when parts are large.
    /// </summary>
    public int MultipartConcurrency { get; set; } = 3;

    /// <summary>
    /// Most bytes of pooled part buffers one multipart upload holds at once: the parts in flight plus the part being
    /// read. Defaults to 64 MiB, which is (3 + 1) × 16 MiB: the default concurrency keeps all three parts in flight
    /// while parts are at most 16 MiB. Larger parts lower the number in flight so the budget holds, but one part is
    /// always allowed, so a single part larger than the budget is uploaded on its own. At least 5 MiB.
    /// </summary>
    public long MultipartMaxBufferedBytes { get; set; } = 64L * 1024 * 1024;
}

/// <summary>Configuration for a <c>scoped</c> disk that prefixes another configured disk.</summary>
public sealed class ScopedDiskOptions : DiskOptions
{
    public override string Driver => "scoped";

    /// <summary>Name of the underlying configured disk.</summary>
    public string Disk { get; set; } = string.Empty;
}

/// <summary>Configuration for a custom driver registered via <see cref="StorageOptions.Extend"/>.</summary>
public sealed class CustomDiskOptions(string driver) : DiskOptions
{
    public override string Driver { get; } = driver ?? throw new ArgumentNullException(nameof(driver));

    public Dictionary<string, object?> Settings { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Top-level storage configuration matching Laravel's <c>config/filesystems.php</c>.</summary>
public sealed class StorageOptions
{
    private readonly Dictionary<string, DiskOptions> _disks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<IServiceProvider, DiskOptions, IStorageDisk>> _drivers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default disk name (Laravel's <c>FILESYSTEM_DISK</c>, default <c>local</c>).</summary>
    public string Default { get; set; } = "local";

    /// <summary>Default cloud disk name (Laravel's <c>FILESYSTEM_CLOUD</c>, default <c>s3</c>).</summary>
    public string DefaultCloud { get; set; } = "s3";

    /// <summary>Configured disks by name.</summary>
    public IReadOnlyDictionary<string, DiskOptions> Disks => _disks;

    /// <summary>Custom driver factories registered via <see cref="Extend"/>.</summary>
    internal IReadOnlyDictionary<string, Func<IServiceProvider, DiskOptions, IStorageDisk>> CustomDrivers => _drivers;

    /// <summary>Symbolic links created by <c>storage:link</c>: link path → target directory.</summary>
    public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);

    /// <summary>Adds a <c>local</c> disk.</summary>
    public StorageOptions AddLocal(string name, Action<LocalDiskOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var options = new LocalDiskOptions();
        configure?.Invoke(options);
        _disks[name] = options;
        return this;
    }

    /// <summary>Adds a <c>public</c> disk (local driver with public visibility and default <c>/storage</c> URL).</summary>
    public StorageOptions AddPublic(string name = "public", Action<LocalDiskOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var options = new LocalDiskOptions
        {
            Root = "storage/app/public",
            Url = "/storage",
            Visibility = StorageVisibility.Public,
            DirectoryVisibility = StorageVisibility.Public,
        };
        configure?.Invoke(options);
        _disks[name] = options;
        return this;
    }

    /// <summary>Adds an <c>s3</c> disk.</summary>
    public StorageOptions AddS3(string name, Action<S3DiskOptions> configure)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new S3DiskOptions();
        configure(options);
        _disks[name] = options;
        return this;
    }

    /// <summary>Adds a <c>scoped</c> disk that prefixes another configured disk.</summary>
    public StorageOptions AddScoped(string name, string disk, string prefix, Action<ScopedDiskOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(disk);
        if (string.IsNullOrEmpty(PathNormalizer.Normalize(prefix, allowEmpty: true)))
            throw new ArgumentException("A scoped disk needs a non-empty prefix (Laravel throws for an empty prefix).", nameof(prefix));
        var options = new ScopedDiskOptions { Disk = disk, Prefix = prefix };
        configure?.Invoke(options);
        _disks[name] = options;
        return this;
    }

    /// <summary>Adds a disk using a pre-constructed <see cref="DiskOptions"/> instance.</summary>
    public StorageOptions AddDisk(string name, DiskOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(options);
        _disks[name] = options;
        return this;
    }

    /// <summary>Registers a custom storage driver factory (Laravel's <c>Storage::extend</c>).</summary>
    public StorageOptions Extend(string driver, Func<IServiceProvider, DiskOptions, IStorageDisk> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(driver);
        ArgumentNullException.ThrowIfNull(factory);
        _drivers[driver] = factory;
        return this;
    }
}
