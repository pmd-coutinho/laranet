using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using LaraNet.Storage;
using LaraNet.Storage.S3;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// S3 multipart decisions and memory bounds against a fake client, with no network: Laravel's threshold rules
/// (<c>Aws\S3\ObjectUploader::requiresMultipart</c>), one buffered part before deciding an unknown length, the byte
/// budget for parts in flight, per-part SSE-C headers, and surfacing every failure when several parts fail.
/// </summary>
[Collection("StorageAllocation")]
public sealed class S3MultipartParityTests
{
    private const int MiB = 1024 * 1024;
    private const int PartMin = 5 * MiB;

    [Fact]
    public async Task Threshold_MatchesObjectUploaderRequiresMultipart()
    {
        // Known length: multipart when size >= mup_threshold. Unknown length: PutObject below one 5 MiB part,
        // multipart from 5 MiB.
        var cases = new (string Name, long Size, bool Seekable, bool Multipart, int Parts)[]
        {
            ("known threshold - 1", 16L * MiB - 1, true, false, 0),
            ("known threshold", 16L * MiB, true, true, 4),
            ("unknown 5 MiB - 1", PartMin - 1, false, false, 0),
            ("unknown 5 MiB", PartMin, false, true, 1),
            ("unknown 6 MiB", 6L * MiB, false, true, 2),
        };

        foreach (var (name, size, seekable, multipart, parts) in cases)
        {
            var client = new FakeS3();
            var pool = new S3MultipartUploadTests.TrackingArrayPool();
            using var disk = new S3Disk("s3", Options(), client, pool);
            using var src = new S3MultipartUploadTests.PatternStream(size, seekable);

            Assert.True(await disk.WriteStreamAsync("f.bin", src), name);

            Assert.True(multipart ? client.Inits == 1 && client.Puts == 0 : client.Inits == 0 && client.Puts == 1,
                $"{name}: puts={client.Puts} inits={client.Inits}, expected {(multipart ? "multipart" : "one PutObject")}.");
            Assert.Equal(multipart ? parts : 0, client.PartSizes.Count);
            Assert.Equal(size, multipart ? client.PartSizes.Values.Sum() : client.PutLength);
            Assert.Equal(0, pool.ActiveCount);
        }
    }

    [Fact]
    public async Task UnknownLength_BuffersOnePartBeforeDeciding_WhateverTheThreshold()
    {
        // A large threshold does not make an unknown length buffer more: one 5 MiB part decides.
        var client = new FakeS3();
        var pool = new S3MultipartUploadTests.TrackingArrayPool();
        using var disk = new S3Disk("s3", Options(o => o.MultipartThresholdBytes = 256L * MiB), client, pool);
        client.OnInitiate = () => client.ActiveAtInitiate = pool.ActiveCount;

        using (var src = new S3MultipartUploadTests.PatternStream(200L * MiB, seekable: false))
            Assert.True(await disk.WriteStreamAsync("big.bin", src));

        Assert.Equal(1, client.Inits);
        Assert.Equal(0, client.Puts);
        Assert.Equal(1, client.ActiveAtInitiate);
        Assert.True(pool.PeakBytes <= 64L * MiB, $"Peak pooled bytes {pool.PeakBytes:N0} exceeded the 64 MiB budget.");

        // Below one part, the single PutObject holds exactly one buffer, even with the 5 GiB maximum threshold.
        var small = new FakeS3();
        var smallPool = new S3MultipartUploadTests.TrackingArrayPool();
        using var smallDisk = new S3Disk("s3", Options(o => o.MultipartThresholdBytes = 5L * 1024 * MiB), small, smallPool);
        using (var src = new S3MultipartUploadTests.PatternStream(4L * MiB, seekable: false))
            Assert.True(await smallDisk.WriteStreamAsync("small.bin", src));
        Assert.Equal(1, small.Puts);
        Assert.Equal(1, smallPool.PeakActive);
        Assert.Equal(0, smallPool.ActiveCount);
    }

    [Fact]
    public async Task ByteBudget_GrowingParts_NeverExceedsTheBudget_AndKeepsOnePartInFlight()
    {
        // Unknown length: parts are 5 MiB (8 MiB arrays) for parts 1-1000, 10 MiB (16) for 1001-2000, 20 MiB (32)
        // for 2001-3000 and 40 MiB (64) from 3001. The default 64 MiB budget allows 4, 4, 2 and 1 buffers: the parts
        // in flight plus the part being read, and when the budget binds the next read waits for a part to finish.
        const long size = 1000L * 5 * MiB + 1000L * 10 * MiB + 1000L * 20 * MiB + 3L * 40 * MiB;
        var client = new FakeS3 { PartDelay = TimeSpan.FromMilliseconds(1) };
        var pool = new S3MultipartUploadTests.TrackingArrayPool();
        using var disk = new S3Disk("s3", Options(), client, pool);

        using (var src = new S3MultipartUploadTests.PatternStream(size, seekable: false, writeBytes: false))
            Assert.True(await disk.WriteStreamAsync("growing.bin", src));

        Assert.Equal(3003, client.PartSizes.Count);
        Assert.Equal(size, client.PartSizes.Values.Sum());
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
        Assert.True(pool.PeakBytes <= 64L * MiB, $"Peak pooled bytes {pool.PeakBytes:N0} exceeded the 64 MiB budget.");

        // Concurrency is real while parts are small, and drops as they grow.
        Assert.Equal(3, client.MaxInFlightForSize(5 * MiB));
        Assert.Equal(3, client.MaxInFlightForSize(10 * MiB));
        Assert.Equal(2, client.MaxInFlightForSize(20 * MiB));
        Assert.Equal(1, client.MaxInFlightForSize(40 * MiB));

        // A budget below one part still uploads, one part at a time.
        var tight = new FakeS3 { PartDelay = TimeSpan.FromMilliseconds(1) };
        var tightPool = new S3MultipartUploadTests.TrackingArrayPool();
        using var tightDisk = new S3Disk("s3", Options(o => o.MultipartMaxBufferedBytes = PartMin), tight, tightPool);
        using (var src = new S3MultipartUploadTests.PatternStream(40L * MiB, seekable: true, writeBytes: false))
            Assert.True(await tightDisk.WriteStreamAsync("tight.bin", src));
        Assert.Equal(8, tight.PartSizes.Count);
        Assert.Equal(1, tight.MaxInFlightForSize(5 * MiB));
        Assert.Equal(1, tightPool.PeakActive);
    }

    [Fact]
    public async Task SseC_AndOtherPerRequestHeaders_ReachEveryUploadPart()
    {
        var client = new FakeS3();
        using var disk = new S3Disk("s3", Options(o =>
        {
            o.DefaultHeaders["x-amz-server-side-encryption-customer-algorithm"] = "AES256";
            o.DefaultHeaders["x-amz-server-side-encryption-customer-key"] = "a2V5LWtleS1rZXkta2V5LWtleS1rZXkta2V5LWtleS0=";
            o.DefaultHeaders["x-amz-server-side-encryption-customer-key-MD5"] = "bWQ1LW1kNS1tZDUtbWQ1LQ==";
        }), client, new S3MultipartUploadTests.TrackingArrayPool());

        var write = new StorageWriteOptions
        {
            Headers = new Dictionary<string, string>
            {
                ["x-amz-request-payer"] = "requester",
                ["x-amz-expected-bucket-owner"] = "111122223333",
                ["Cache-Control"] = "no-cache",
            },
        };
        using (var src = new S3MultipartUploadTests.PatternStream(17L * MiB, seekable: false))
            Assert.True(await disk.WriteStreamAsync("sse.bin", src, write));

        Assert.Equal(4, client.Parts.Count);
        foreach (var part in client.Parts)
        {
            Assert.Equal(ServerSideEncryptionCustomerMethod.AES256, part.ServerSideEncryptionCustomerMethod);
            Assert.Equal("a2V5LWtleS1rZXkta2V5LWtleS1rZXkta2V5LWtleS0=", part.ServerSideEncryptionCustomerProvidedKey);
            Assert.Equal("bWQ1LW1kNS1tZDUtbWQ1LQ==", part.ServerSideEncryptionCustomerProvidedKeyMD5);
            Assert.Equal(RequestPayer.Requester, part.RequestPayer);
            Assert.Equal("111122223333", part.ExpectedBucketOwner);
        }
    }

    [Fact]
    public async Task SeveralFailingParts_SurfaceEveryFailure_AsOneAggregateException()
    {
        // Parts 2 and 3 fail together once both have started; part 1 waits until it is cancelled.
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var client = new FakeS3
        {
            OnPart = async (part, ct) =>
            {
                if (part.PartNumber == 1)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return;
                }
                if (Interlocked.Increment(ref started) == 2)
                    bothStarted.SetResult();
                await bothStarted.Task;
                throw new AmazonS3Exception($"part {part.PartNumber} failed") { StatusCode = HttpStatusCode.InternalServerError };
            },
        };
        var pool = new S3MultipartUploadTests.TrackingArrayPool();
        using var disk = new S3Disk("s3", Options(o => o.Throw = true), client, pool);

        using var src = new S3MultipartUploadTests.PatternStream(26L * MiB, seekable: true);
        var ex = await Assert.ThrowsAsync<StorageException>(() => disk.WriteStreamAsync("fail.bin", src));

        var aggregate = Assert.IsType<AggregateException>(ex.InnerException);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.All(aggregate.InnerExceptions, e => Assert.IsType<AmazonS3Exception>(e));
        Assert.Equal(new[] { "part 2 failed", "part 3 failed" }, aggregate.InnerExceptions.Select(e => e.Message).Order());
        Assert.Equal(1, client.Aborts);
        Assert.Equal(0, client.Completes);
        Assert.Equal(0, pool.ActiveCount);
        Assert.Equal(0, pool.DoubleReturns);
    }

    private static S3DiskOptions Options(Action<S3DiskOptions>? configure = null)
    {
        var options = new S3DiskOptions
        {
            Key = "k",
            Secret = "s",
            Bucket = "b",
            Endpoint = "http://127.0.0.1:9",
            UsePathStyleEndpoint = true,
            Throw = true,
        };
        configure?.Invoke(options);
        return options;
    }

    /// <summary>An S3 client that records requests and answers them without a network.</summary>
    private sealed class FakeS3() : AmazonS3Client(new BasicAWSCredentials("k", "s"),
        new AmazonS3Config { ServiceURL = "http://127.0.0.1:9", ForcePathStyle = true })
    {
        private readonly ConcurrentDictionary<int, int> _maxInFlightBySize = new();
        private readonly ConcurrentDictionary<int, StrongBox<int>> _inFlightBySize = new();

        public Func<UploadPartRequest, CancellationToken, Task>? OnPart { get; init; }
        public Action? OnInitiate { get; set; }
        public TimeSpan PartDelay { get; init; }
        public ConcurrentQueue<UploadPartRequest> Parts { get; } = new();
        public ConcurrentDictionary<int, long> PartSizes { get; } = new();
        public int Puts, Inits, Completes, Aborts, ActiveAtInitiate = -1;
        public long PutLength = -1;

        /// <summary>The most parts of this size that were in flight at the same time.</summary>
        public int MaxInFlightForSize(int partSize) => _maxInFlightBySize.TryGetValue(partSize, out var n) ? n : 0;

        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Puts);
            PutLength = request.InputStream.Length - request.InputStream.Position;
            return Task.FromResult(new PutObjectResponse());
        }

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(InitiateMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Inits);
            OnInitiate?.Invoke();
            return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "upload-1" });
        }

        public override async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
        {
            var size = (int)request.PartSize!.Value;
            var counter = _inFlightBySize.GetOrAdd(size, _ => new StrongBox<int>());
            var now = Interlocked.Increment(ref counter.Value);
            _maxInFlightBySize.AddOrUpdate(size, now, (_, prev) => Math.Max(prev, now));
            try
            {
                Parts.Enqueue(request);
                PartSizes[request.PartNumber!.Value] = request.PartSize!.Value;
                if (OnPart is not null)
                    await OnPart(request, cancellationToken);
                else if (PartDelay > TimeSpan.Zero)
                    await Task.Delay(PartDelay, cancellationToken);
                else
                    await Task.Yield();
                return new UploadPartResponse { ETag = $"\"etag-{request.PartNumber}\"" };
            }
            finally
            {
                Interlocked.Decrement(ref counter.Value);
            }
        }

        public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(CompleteMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Completes);
            return Task.FromResult(new CompleteMultipartUploadResponse());
        }

        public override Task<AbortMultipartUploadResponse> AbortMultipartUploadAsync(AbortMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Aborts);
            return Task.FromResult(new AbortMultipartUploadResponse());
        }
    }
}
