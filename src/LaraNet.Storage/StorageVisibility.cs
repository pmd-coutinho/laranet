namespace LaraNet.Storage;

/// <summary>Laravel's file/directory visibility (<c>public</c> or <c>private</c>).</summary>
public enum StorageVisibility
{
    Private = 0,
    Public = 1,
}

/// <summary>Per-write options passed to <c>PutAsync</c>, <c>WriteStreamAsync</c>, <c>PutFileAsync</c> and <c>PutFileAsAsync</c>.</summary>
public sealed class StorageWriteOptions
{
    public StorageVisibility? Visibility { get; init; }

    public StorageVisibility? DirectoryVisibility { get; init; }

    /// <summary>Explicit MIME type (Content-Type) for S3 uploads.</summary>
    public string? ContentType { get; init; }

    /// <summary>Additional headers or metadata (e.g. <c>Cache-Control</c>, <c>Content-Disposition</c>, <c>x-amz-meta-*</c>).</summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public static StorageWriteOptions Public { get; } = new() { Visibility = StorageVisibility.Public };

    public static StorageWriteOptions Private { get; } = new() { Visibility = StorageVisibility.Private };
}

/// <summary>Result of <see cref="IStorageDisk.TemporaryUploadUrl"/>: the presigned PUT URL and the headers the client must send.</summary>
public sealed record TemporaryUploadUrl(string Url, IReadOnlyDictionary<string, string> Headers);

/// <summary>Base exception for storage failures when a disk has <see cref="DiskOptions.Throw"/> enabled.</summary>
public class StorageException : IOException
{
    public StorageException(string message) : base(message) { }
    public StorageException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Thrown when a path attempts to escape the disk root (traversal, symlink escape, NUL byte, or invalid root).</summary>
public sealed class StoragePathTraversalException : StorageException
{
    public StoragePathTraversalException(string message) : base(message) { }
}

/// <summary>
/// Thrown when a key is longer than <see cref="PathNormalizer.MaxKeyBytes"/> UTF-8 bytes, or one of its segments is
/// longer than <see cref="PathNormalizer.MaxSegmentBytes"/>. Existence checks answer false for such a key; other
/// operations follow the disk's <c>Throw</c> setting.
/// </summary>
public sealed class StorageKeyTooLongException : StorageException
{
    public StorageKeyTooLongException(string message) : base(message) { }
}

/// <summary>Thrown when a mutating operation is attempted on a read-only disk.</summary>
public sealed class StorageReadOnlyException : StorageException
{
    public StorageReadOnlyException(string message) : base(message) { }
}
