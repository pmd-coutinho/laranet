using LaraNet.Core.Validation;
using LaraNet.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Storage;

[CollectionDefinition("StorageAllocation", DisableParallelization = true)]
public sealed class StorageAllocationCollection;

/// <summary>
/// Finding 16 (ValidationFile stores buffered the whole file), the S3 read paths, Finding 26 (local upload URLs) and
/// the parent-segment check of the normalizer on its own. The allocation tests run alone so that the process-wide
/// allocation counter measures only the operation under test.
/// </summary>
[Collection("StorageAllocation")]
public sealed class StorageStreamingStoresM20Tests(ITestOutputHelper output) : IDisposable
{
    private const long FileBytes = 64L * 1024 * 1024;
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-stores-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    [Fact]
    public async Task Finding16_ValidationFileStore_OnTheLocalDisk_StreamsInsteadOfBuffering()
    {
        var source = CreatePatternFile(Path.Combine(_root, "upload.bin"));
        var disk = new LocalDisk("local", new LocalDiskOptions { Root = Path.Combine(_root, "disk") });
        await using var stream = File.OpenRead(source);
        var file = ValidationFile.FromFormFile(new FormFile(stream, 0, FileBytes, "cover", "cover.bin"));

        var (stored, allocated) = await MeasureAsync(() => disk.PutFileAsAsync("covers", file, "cover.bin"));

        output.WriteLine($"local ValidationFile store of {FileBytes:N0} bytes allocated {allocated:N0} bytes");
        Assert.Equal("covers/cover.bin", stored);
        Assert.Equal(FileBytes, await disk.SizeAsync("covers/cover.bin"));
        Assert.True(allocated < 4L * 1024 * 1024, $"Storing a 64 MiB ValidationFile allocated {allocated:N0} bytes.");
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding16_ValidationFileStore_OnS3_UsesMultipartWithBoundedMemory()
    {
        var source = CreatePatternFile(Path.Combine(_root, "upload.bin"));
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await using var stream = File.OpenRead(source);
        var file = ValidationFile.FromFormFile(new FormFile(stream, 0, FileBytes, "cover", "cover.bin"));

        var (stored, allocated) = await MeasureAsync(() => env.Disk.PutFileAsAsync("covers", file, "cover.bin"));

        output.WriteLine($"S3 ValidationFile store of {FileBytes:N0} bytes allocated {allocated:N0} bytes");
        Assert.Equal("covers/cover.bin", stored);
        var head = await env.Client.GetObjectMetadataAsync(env.Bucket, "covers/cover.bin");
        Assert.Equal(FileBytes, head.ContentLength);
        Assert.EndsWith("-13\"", head.ETag); // 64 MiB in 5 MiB parts: multipart, not one buffered PutObject.
        // The old path copied to a growing MemoryStream, then ToArray: at least twice the file size.
        Assert.True(allocated < FileBytes / 2, $"Storing a 64 MiB ValidationFile on S3 allocated {allocated:N0} bytes.");
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding16_S3ReadPaths_StreamTheObject()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await using (var write = File.OpenRead(CreatePatternFile(Path.Combine(_root, "object.bin"))))
            Assert.True(await env.Disk.WriteStreamAsync("object.bin", write));

        var buffer = new byte[64 * 1024];
        var (read, readAllocated) = await MeasureAsync(async () =>
        {
            long total = 0;
            await using var stream = await env.Disk.ReadStreamAsync("object.bin");
            int n;
            while ((n = await stream!.ReadAsync(buffer)) > 0)
                total += n;
            return total;
        });
        var (checksum, checksumAllocated) = await MeasureAsync(() => env.Disk.ChecksumAsync("object.bin", "sha256"));

        output.WriteLine($"S3 read stream of {FileBytes:N0} bytes allocated {readAllocated:N0} bytes");
        output.WriteLine($"S3 sha256 checksum of {FileBytes:N0} bytes allocated {checksumAllocated:N0} bytes");
        Assert.Equal(FileBytes, read);
        Assert.NotNull(checksum);
        Assert.True(readAllocated < 8L * 1024 * 1024, $"Reading 64 MiB from S3 allocated {readAllocated:N0} bytes.");
        Assert.True(checksumAllocated < 8L * 1024 * 1024, $"Hashing 64 MiB from S3 allocated {checksumAllocated:N0} bytes.");
    }

    [Fact]
    public async Task Finding16_FailedValidationFile_IsNeverStoredAsAnEmptyFile()
    {
        var silent = new LocalDisk("local", new LocalDiskOptions { Root = Path.Combine(_root, "silent") });
        Assert.Null(await silent.PutFileAsAsync("covers", ValidationFile.Failed("cover.png"), "cover.png"));
        Assert.False(await silent.ExistsAsync("covers/cover.png"));
        Assert.Throws<InvalidOperationException>(() => ValidationFile.Failed("cover.png").OpenReadStream());

        var strict = new LocalDisk("strict", new LocalDiskOptions { Root = Path.Combine(_root, "strict"), Throw = true });
        await Assert.ThrowsAsync<StorageException>(() => strict.PutFileAsAsync("covers", ValidationFile.Failed("cover.png"), "cover.png"));
        Assert.False(await strict.ExistsAsync("covers/cover.png"));
    }

    [Fact]
    public void Finding26_LocalUploadUrls_AreLeftOut_UnlessACallbackBuildsThem()
    {
        var disk = new LocalDisk("local", new LocalDiskOptions { Root = Path.Combine(_root, "disk") });
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.Throws<NotSupportedException>(() => disk.TemporaryUploadUrl("a.txt", expiry));

        disk.BuildTemporaryUploadUrlsUsing((path, expiration, _) =>
            new TemporaryUploadUrl($"https://uploads.example/{path}?e={expiration.ToUnixTimeSeconds()}", new Dictionary<string, string>()));
        var url = disk.TemporaryUploadUrl("dir/a.txt", expiry);
        Assert.Equal($"https://uploads.example/dir/a.txt?e={expiry.ToUnixTimeSeconds()}", url.Url);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("a/..")]
    [InlineData("../a")]
    [InlineData("a\\..\\b")]
    public void ParentSegments_AreRejectedByTheNormalizerItself(string path)
        => Assert.Throws<StoragePathTraversalException>(() => PathNormalizer.Normalize(path));

    private static async Task<(T Result, long Allocated)> MeasureAsync<T>(Func<Task<T>> operation)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await operation();
        return (result, GC.GetTotalAllocatedBytes(precise: true) - before);
    }

    private static string CreatePatternFile(string path)
    {
        var chunk = new byte[1024 * 1024];
        for (var i = 0; i < chunk.Length; i++)
            chunk[i] = (byte)(i * 31 + 7);
        using var file = File.Create(path);
        for (var written = 0L; written < FileBytes; written += chunk.Length)
            file.Write(chunk);
        return path;
    }
}
