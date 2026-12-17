using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using LaraNet.Storage;
using LaraNet.Storage.S3;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Tests against local MinIO for the S3 multipart threshold (Laravel's: <c>Aws\S3\ObjectUploader::requiresMultipart</c>),
/// concurrent multipart uploads, pooled-buffer lifetime, aborts on failure and cancellation, and PartETag order.
/// </summary>
public sealed class S3MultipartUploadTests
{
    private const long MiB = 1024L * 1024;
    private const long DefaultThreshold = 16L * MiB;
    private const long PartSize = 5L * MiB;

    [Fact]
    public void Options_DefaultsMatchLaravelAndAwsPhpSdk_AndValidationRejectsInvalidValues()
    {
        var defaults = new S3DiskOptions();
        Assert.Equal(16L * 1024 * 1024, defaults.MultipartThresholdBytes);
        Assert.Equal(3, defaults.MultipartConcurrency);
        Assert.Equal(64L * 1024 * 1024, defaults.MultipartMaxBufferedBytes);

        Assert.Throws<ArgumentOutOfRangeException>(() => new S3Disk("s3", new S3DiskOptions
        {
            Key = "k", Secret = "s", Bucket = "b", MultipartThresholdBytes = -1,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new S3Disk("s3", new S3DiskOptions
        {
            Key = "k", Secret = "s", Bucket = "b", MultipartThresholdBytes = 5L * 1024 * 1024 * 1024 + 1,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new S3Disk("s3", new S3DiskOptions
        {
            Key = "k", Secret = "s", Bucket = "b", MultipartConcurrency = 0,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new S3Disk("s3", new S3DiskOptions
        {
            Key = "k", Secret = "s", Bucket = "b", MultipartConcurrency = -2,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new S3Disk("s3", new S3DiskOptions
        {
            Key = "k", Secret = "s", Bucket = "b", MultipartMaxBufferedBytes = PartSize - 1,
        }));

        using var parent = new S3Disk("parent", new S3DiskOptions
        {
            Key = "k", Secret = "s", Bucket = "b",
            MultipartThresholdBytes = 8L * MiB,
            MultipartConcurrency = 5,
            MultipartMaxBufferedBytes = 96L * MiB,
        });
        using var scoped = parent.CreateScope("scoped", "sub", overrides: null);
        var scopedOptions = Assert.IsType<S3DiskOptions>(scoped.Options);
        Assert.Equal(8L * MiB, scopedOptions.MultipartThresholdBytes);
        Assert.Equal(5, scopedOptions.MultipartConcurrency);
        Assert.Equal(96L * MiB, scopedOptions.MultipartMaxBufferedBytes);
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task RoundTrips_AcrossDefaultThreshold_SeekableAndUnknownLength_VerifySha256()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        var pool = new TrackingArrayPool();
        var disk = new S3Disk("s3", env.Options, env.Client, pool);

        // A known length goes multipart from the threshold (>=); an unknown length from one full 5 MiB part.
        var cases = new (string Name, long Size, bool SeekableMultipart, bool UnknownMultipart)[]
        {
            ("zero", 0, false, false),
            ("one", 1, false, false),
            ("part-minus-1", PartSize - 1, false, false),
            ("part", PartSize, false, true),
            ("threshold-minus-1", DefaultThreshold - 1, false, true),
            ("threshold-16m", DefaultThreshold, true, true),
            ("threshold-plus-1", DefaultThreshold + 1, true, true),
            ("non-multiple", 22L * MiB + 12_345, true, true),
        };

        foreach (var (name, size, seekableMultipart, unknownMultipart) in cases)
        {
            var expectedSha256 = ComputePatternSha256(size);

            // 1. Seekable stream (start with non-zero Position when size > 0 to verify rewind).
            var seekKey = $"seekable/{name}.bin";
            var seekBytes = BuildPatternBytes(size);
            using (var seekable = new MemoryStream(seekBytes, writable: false))
            {
                if (size > 0)
                    seekable.Position = Math.Min(size, 7);
                Assert.True(await disk.WriteStreamAsync(seekKey, seekable));
                // Caller's stream must stay open.
                Assert.True(seekable.CanRead);
            }

            await AssertUploadedObjectAsync(env, disk, seekKey, size, expectedSha256, seekableMultipart);

            // 2. Unknown-length non-seekable stream.
            var streamKey = $"unknown/{name}.bin";
            using (var nonSeekable = new PatternStream(size, seekable: false))
            {
                Assert.True(await disk.WriteStreamAsync(streamKey, nonSeekable));
                Assert.True(nonSeekable.CanRead);
            }

            await AssertUploadedObjectAsync(env, disk, streamKey, size, expectedSha256, unknownMultipart);
        }

        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task RoundTrips_AcrossCustomThreshold_RespectsConfiguredThreshold()
    {
        const long customThreshold = 6L * MiB;
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        var options = CloneOptions(env.Options);
        options.MultipartThresholdBytes = customThreshold;
        options.MultipartConcurrency = 2;

        var pool = new TrackingArrayPool();
        var disk = new S3Disk("custom", options, env.Client, pool);

        // The threshold applies to known lengths only; an unknown length of 5 MiB or more always goes multipart.
        var cases = new (string Name, long Size, bool SeekableMultipart)[]
        {
            ("below", customThreshold - 1, false),
            ("at", customThreshold, true),
            ("above", customThreshold + 1, true),
            ("16m", 16L * MiB, true),
        };

        foreach (var (name, size, seekableMultipart) in cases)
        {
            var expectedSha256 = ComputePatternSha256(size);

            using (var seekable = new PatternStream(size, seekable: true))
                Assert.True(await disk.WriteStreamAsync($"seek/{name}.bin", seekable));
            await AssertUploadedObjectAsync(env, disk, $"seek/{name}.bin", size, expectedSha256, seekableMultipart);

            using (var nonSeekable = new PatternStream(size, seekable: false))
                Assert.True(await disk.WriteStreamAsync($"stream/{name}.bin", nonSeekable));
            await AssertUploadedObjectAsync(env, disk, $"stream/{name}.bin", size, expectedSha256, expectMultipart: true);
        }

        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task MultipartUpload_PreservesContentType_Acl_AndMetadata()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        var recording = new RecordingS3Client(env.Client);
        var options = CloneOptions(env.Options);
        options.UseAcls = true;
        options.DefaultHeaders["x-amz-meta-default"] = "from-disk";
        var disk = new S3Disk("meta", options, recording);

        const long size = 17L * MiB;
        var writeOptions = new StorageWriteOptions
        {
            Visibility = StorageVisibility.Public,
            ContentType = "application/x-laranet-test",
            Headers = new Dictionary<string, string>
            {
                ["Cache-Control"] = "public, max-age=3600",
                ["Content-Disposition"] = "attachment; filename=\"bundle.bin\"",
                ["x-amz-meta-author"] = "laranet",
                ["x-amz-meta-purpose"] = "multipart-metadata",
            },
        };

        using (var src = new PatternStream(size, seekable: false))
            Assert.True(await disk.WriteStreamAsync("meta/bundle.bin", src, writeOptions));

        Assert.Equal(S3CannedACL.PublicRead, Assert.Single(recording.InitiatedAcls));

        var head = await env.Client.GetObjectMetadataAsync(env.Bucket, "meta/bundle.bin");
        Assert.Equal(size, head.ContentLength);
        Assert.Contains("-", head.ETag);
        Assert.Equal("application/x-laranet-test", head.Headers.ContentType);
        Assert.Equal("public, max-age=3600", head.Headers.CacheControl);
        Assert.Equal("attachment; filename=\"bundle.bin\"", head.Headers.ContentDisposition);
        Assert.Equal("from-disk", head.Metadata["x-amz-meta-default"]);
        Assert.Equal("laranet", head.Metadata["x-amz-meta-author"]);
        Assert.Equal("multipart-metadata", head.Metadata["x-amz-meta-purpose"]);
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task FailureMidUpload_StreamThrows_AbortsUpload_AndNeverMisusesPooledBuffers()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        var pool = new TrackingArrayPool();
        var disk = new S3Disk("fail-stream", env.Options, env.Client, pool);

        // Fail after 22 MiB: past the 16 MiB threshold so multipart is initiated and parts are in flight.
        using var failing = new FailingAfterStream(22L * MiB);
        var ex = await Assert.ThrowsAsync<StorageException>(() => disk.WriteStreamAsync("aborted-throw.bin", failing));
        Assert.IsType<IOException>(ex.InnerException);

        var uploads = await env.Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = env.Bucket });
        Assert.Empty(uploads.MultipartUploads ?? []);
        Assert.False(await disk.FileExistsAsync("aborted-throw.bin"));
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
        Assert.True(pool.PeakActive <= env.Options.MultipartConcurrency + 1,
            $"Peak active buffers {pool.PeakActive} exceeded concurrency + 1 ({env.Options.MultipartConcurrency + 1}).");
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task CancellationMidUpload_AbortsUpload_AndNeverMisusesPooledBuffers()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        var pool = new TrackingArrayPool();
        var disk = new S3Disk("cancel-stream", env.Options, env.Client, pool);

        using var cts = new CancellationTokenSource();
        using var cancelling = new CancellingAfterStream(22L * MiB, cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            disk.WriteStreamAsync("aborted-cancel.bin", cancelling, ct: cts.Token));

        var uploads = await env.Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = env.Bucket });
        Assert.Empty(uploads.MultipartUploads ?? []);
        Assert.False(await disk.FileExistsAsync("aborted-cancel.bin"));
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
        Assert.True(pool.PeakActive <= env.Options.MultipartConcurrency + 1,
            $"Peak active buffers {pool.PeakActive} exceeded concurrency + 1 ({env.Options.MultipartConcurrency + 1}).");
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task FailureMidUpload_PartUploadFails_AbortsUpload_AndSurfacesRealFailure()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        using var failingClient = new FailingPartClient(env.Client, failPartNumber: 2);
        var pool = new TrackingArrayPool();
        var disk = new S3Disk("fail-part", env.Options, failingClient, pool);

        using var src = new PatternStream(26L * MiB, seekable: true);
        var ex = await Assert.ThrowsAsync<StorageException>(() => disk.WriteStreamAsync("aborted-part.bin", src));
        Assert.IsType<AmazonS3Exception>(ex.InnerException);

        var uploads = await env.Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = env.Bucket });
        Assert.Empty(uploads.MultipartUploads ?? []);
        Assert.False(await env.Disk.FileExistsAsync("aborted-part.bin"));
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task ConcurrentParts_OutOfOrderCompletion_AssemblesPartETagsInOrder()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        using var reorderingClient = new OutOfOrderPartClient(env.Client);
        var pool = new TrackingArrayPool();
        var disk = new S3Disk("reorder", env.Options, reorderingClient, pool);

        const long size = 22L * MiB + 777; // 5 parts (5+5+5+5+2 MiB + 777 B)
        var expectedSha256 = ComputePatternSha256(size);

        using (var src = new PatternStream(size, seekable: true))
            Assert.True(await disk.WriteStreamAsync("ordered.bin", src));

        // Prove concurrency actually happened and PartETags were passed in ascending part order.
        Assert.True(reorderingClient.MaxConcurrentParts >= 2,
            $"Expected concurrent part uploads (>= 2), observed max {reorderingClient.MaxConcurrentParts}.");
        Assert.Equal([1, 2, 3, 4, 5], reorderingClient.CompletedPartNumbers);

        // Verify the assembled object bytes match the exact SHA-256 (swapping any two parts changes the hash).
        Assert.Equal(size, await disk.SizeAsync("ordered.bin"));
        Assert.Equal(expectedSha256, await disk.ChecksumAsync("ordered.bin", "sha256"));
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
    }

    private static async Task AssertUploadedObjectAsync(
        MinioTestBucket env, S3Disk disk, string key, long expectedSize, string expectedSha256, bool expectMultipart)
    {
        var head = await env.Client.GetObjectMetadataAsync(env.Bucket, key);
        Assert.Equal(expectedSize, head.ContentLength);
        if (expectMultipart)
        {
            var expectedParts = (int)((expectedSize + PartSize - 1) / PartSize);
            Assert.EndsWith($"-{expectedParts}\"", head.ETag);
        }
        else
        {
            Assert.DoesNotContain("-", head.ETag);
        }
        Assert.Equal(expectedSha256, await disk.ChecksumAsync(key, "sha256"));
    }

    internal static S3DiskOptions CloneOptions(S3DiskOptions source) => new()
    {
        Key = source.Key,
        Secret = source.Secret,
        Token = source.Token,
        Region = source.Region,
        Bucket = source.Bucket,
        Endpoint = source.Endpoint,
        UsePathStyleEndpoint = source.UsePathStyleEndpoint,
        Root = source.Root,
        Url = source.Url,
        TemporaryUrl = source.TemporaryUrl,
        UseAcls = source.UseAcls,
        MultipartThresholdBytes = source.MultipartThresholdBytes,
        MultipartConcurrency = source.MultipartConcurrency,
        MultipartMaxBufferedBytes = source.MultipartMaxBufferedBytes,
        Visibility = source.Visibility,
        Throw = source.Throw,
        Report = source.Report,
        RetainVisibility = source.RetainVisibility,
    };

    internal static byte PatternByte(long offset)
        => (byte)((offset * 31 + (offset >> 16) * 17 + (offset >> 22) * 7) & 0xFF);

    private static byte[] BuildPatternBytes(long length)
    {
        var data = new byte[length];
        for (var i = 0; i < data.Length; i++)
            data[i] = PatternByte(i);
        return data;
    }

    internal static string ComputePatternSha256(long length)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var chunk = new byte[64 * 1024];
        long pos = 0;
        while (pos < length)
        {
            var n = (int)Math.Min(chunk.Length, length - pos);
            for (var i = 0; i < n; i++)
                chunk[i] = PatternByte(pos + i);
            hasher.AppendData(chunk, 0, n);
            pos += n;
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    /// <summary>The pattern bytes; with <paramref name="writeBytes"/> false, reads only advance (for huge fakes).</summary>
    internal sealed class PatternStream(long length, bool seekable, bool writeBytes = true) : Stream
    {
        private long _pos;
        private bool _disposed;

        public override bool CanRead => !_disposed;
        public override bool CanSeek => seekable && !_disposed;
        public override bool CanWrite => false;
        public override long Length => seekable ? length : throw new NotSupportedException();
        public override long Position
        {
            get => seekable ? _pos : throw new NotSupportedException();
            set
            {
                if (!seekable) throw new NotSupportedException();
                _pos = value;
            }
        }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_pos >= length) return 0;
            var n = (int)Math.Min(buffer.Length, length - _pos);
            if (writeBytes)
                for (var i = 0; i < n; i++)
                    buffer[i] = PatternByte(_pos + i);
            _pos += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!seekable) throw new NotSupportedException();
            _pos = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _pos + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _pos;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FailingAfterStream(long failAt) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pos >= failAt)
                throw new IOException("synthetic mid-upload failure");
            var n = (int)Math.Min(buffer.Length, failAt - _pos);
            buffer.Span[..n].Fill(0x5A);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancellingAfterStream(long cancelAt, CancellationTokenSource cts) : Stream
    {
        private long _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pos >= cancelAt)
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            var n = (int)Math.Min(buffer.Length, cancelAt - _pos);
            buffer.Span[..n].Fill(0x3C);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Tracks every rented buffer to prove zero leaks and zero double returns, and records the peak number of
    /// buffers out and the peak bytes out, counted by the real array lengths <see cref="ArrayPool{T}.Shared"/> hands
    /// out (a 5 MiB rent returns an 8 MiB array).
    /// </summary>
    internal sealed class TrackingArrayPool : ArrayPool<byte>
    {
        private readonly ConcurrentDictionary<byte[], byte> _checkedOut = new(ReferenceEqualityComparer.Instance);
        private int _active;
        private int _peak;
        private int _doubleReturns;
        private long _bytes;
        private long _peakBytes;

        public int ActiveCount => Volatile.Read(ref _active);
        public int PeakActive => Volatile.Read(ref _peak);
        public int DoubleReturns => Volatile.Read(ref _doubleReturns);
        public long ActiveBytes => Interlocked.Read(ref _bytes);
        public long PeakBytes => Interlocked.Read(ref _peakBytes);

        public override byte[] Rent(int minimumLength)
        {
            var buf = ArrayPool<byte>.Shared.Rent(minimumLength);
            if (!_checkedOut.TryAdd(buf, 0))
                throw new InvalidOperationException("ArrayPool returned an already checked-out buffer.");
            var now = Interlocked.Increment(ref _active);
            int prev;
            while (now > (prev = Volatile.Read(ref _peak)))
                Interlocked.CompareExchange(ref _peak, now, prev);
            var bytes = Interlocked.Add(ref _bytes, buf.Length);
            long prevBytes;
            while (bytes > (prevBytes = Interlocked.Read(ref _peakBytes)))
                Interlocked.CompareExchange(ref _peakBytes, bytes, prevBytes);
            return buf;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!_checkedOut.TryRemove(array, out _))
            {
                Interlocked.Increment(ref _doubleReturns);
                throw new InvalidOperationException("Pooled buffer was returned twice or never rented from this pool.");
            }
            Interlocked.Decrement(ref _active);
            Interlocked.Add(ref _bytes, -array.Length);
            ArrayPool<byte>.Shared.Return(array, clearArray);
        }
    }

    private sealed class RecordingS3Client(AmazonS3Client inner) : AmazonS3Client(
        new BasicAWSCredentials(StorageTestSupport.MinioKey, StorageTestSupport.MinioSecret), (AmazonS3Config)inner.Config)
    {
        public List<S3CannedACL?> InitiatedAcls { get; } = [];

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(
            InitiateMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            InitiatedAcls.Add(request.CannedACL);
            return base.InitiateMultipartUploadAsync(request, cancellationToken);
        }
    }

    private sealed class FailingPartClient(AmazonS3Client inner, int failPartNumber) : AmazonS3Client(
        new BasicAWSCredentials(StorageTestSupport.MinioKey, StorageTestSupport.MinioSecret), (AmazonS3Config)inner.Config)
    {
        public override async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
        {
            if (request.PartNumber == failPartNumber)
                throw new AmazonS3Exception("synthetic part upload failure") { StatusCode = HttpStatusCode.InternalServerError };
            await Task.Delay(30, cancellationToken);
            return await base.UploadPartAsync(request, cancellationToken);
        }
    }

    private sealed class OutOfOrderPartClient(AmazonS3Client inner) : AmazonS3Client(
        new BasicAWSCredentials(StorageTestSupport.MinioKey, StorageTestSupport.MinioSecret), (AmazonS3Config)inner.Config)
    {
        private int _inFlight;
        private int _maxInFlight;

        public int MaxConcurrentParts => Volatile.Read(ref _maxInFlight);
        public List<int> CompletedPartNumbers { get; } = [];

        public override async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref _inFlight);
            int prev;
            while (current > (prev = Volatile.Read(ref _maxInFlight)))
                Interlocked.CompareExchange(ref _maxInFlight, current, prev);

            try
            {
                // Delay earlier parts so later parts finish first, forcing out-of-order completion.
                var delayMs = request.PartNumber switch
                {
                    1 => 150,
                    2 => 75,
                    _ => 0,
                };
                if (delayMs > 0)
                    await Task.Delay(delayMs, cancellationToken);

                return await base.UploadPartAsync(request, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(
            CompleteMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            CompletedPartNumbers.AddRange(request.PartETags.Select(p => p.PartNumber ?? 0));
            return base.CompleteMultipartUploadAsync(request, cancellationToken);
        }
    }
}

/// <summary>
/// Isolated memory test for a 256 MiB unknown-length S3 upload (runs in the non-parallel StorageAllocation collection).
/// It measures two separate things: the pooled part buffers the upload holds at its peak, and the managed
/// allocations apart from those buffers (SDK requests, HTTP, part streams).
/// </summary>
[Collection("StorageAllocation")]
public sealed class S3MultipartBoundedMemoryTests(ITestOutputHelper output)
{
    private const long MiB = 1024L * 1024;

#if !DEBUG
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task BoundedMemory_256MiBUnknownLengthUpload_StaysWithinConcurrencyPlusOnePartBuffers()
    {
        const long totalBytes = 256L * MiB;
        const long pooledPartArray = 8L * MiB; // ArrayPool<byte>.Shared.Rent(5 MiB) returns an 8 MiB array
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(throwOnError: true);
        var concurrency = env.Options.MultipartConcurrency; // 3
        var pool = new S3MultipartUploadTests.TrackingArrayPool();
        var disk = new S3Disk("bounded", env.Options, env.Client, pool);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Warm up the HTTP connection pool and ArrayPool<byte>.Shared with one small multipart upload. The 256 MiB
        // upload then reuses the pooled 8 MiB arrays, so the allocation figure below excludes the part buffers;
        // PeakBytes measures those instead.
        using (var warmup = new S3MultipartUploadTests.PatternStream(17L * MiB, seekable: false))
            Assert.True(await disk.WriteStreamAsync("warmup.bin", warmup));

        var peakBefore = pool.PeakBytes;
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        using (var src = new S3MultipartUploadTests.PatternStream(totalBytes, seekable: false))
            Assert.True(await disk.WriteStreamAsync("large-256m.bin", src));
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;

        output.WriteLine($"256 MiB unknown-length S3 upload: peak pooled part buffers {pool.PeakActive} ({pool.PeakBytes / (double)MiB:F0} MiB, warm-up peak {peakBefore / (double)MiB:F0} MiB); other managed allocations {allocated:N0} bytes ({allocated / (double)MiB:F2} MiB)");

        Assert.Equal(totalBytes, await disk.SizeAsync("large-256m.bin"));
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);

        // The pooled buffers: at most (concurrency + 1) arrays of 8 MiB = 32 MiB, within the 64 MiB byte budget.
        Assert.True(pool.PeakActive <= concurrency + 1,
            $"Peak active buffers {pool.PeakActive} exceeded concurrency + 1 ({concurrency + 1}).");
        Assert.True(pool.PeakBytes <= (concurrency + 1) * pooledPartArray,
            $"Peak pooled bytes {pool.PeakBytes:N0} exceeded {(concurrency + 1) * pooledPartArray:N0}.");
        Assert.True(pool.PeakBytes <= env.Options.MultipartMaxBufferedBytes);

        // Everything else the upload allocates for 52 parts: it must not grow with the object (no whole-object copy).
        var overheadBudget = 24L * MiB;
        Assert.True(allocated <= overheadBudget,
            $"256 MiB unknown-length upload allocated {allocated:N0} bytes ({allocated / (double)MiB:F2} MiB) besides its pooled buffers, over {overheadBudget / (double)MiB:F0} MiB.");
    }
#endif
}
