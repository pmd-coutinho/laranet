using System.Security.Cryptography;
using LaraNet.Storage;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed class StorageStreamingM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-stream-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    [Fact]
    public async Task LocalDisk_Streams32MiB_WithoutBufferingWholeFile()
    {
        const long totalBytes = 32L * 1024 * 1024; // 32 MiB >> 64 KiB buffer
        var disk = new LocalDisk("local", new LocalDiskOptions { Root = _root });

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Write 32 MiB from a non-seekable synthetic stream in bounded 64 KiB chunks
        await using (var src = new SyntheticPatternStream(totalBytes))
        {
            Assert.True(await disk.WriteStreamAsync("large.bin", src));
            Assert.True(src.MaxReadChunk <= 64 * 1024, $"Max write read-chunk was {src.MaxReadChunk:N0} bytes.");
            Assert.True(src.ReadCalls >= 512, $"Expected >= 512 chunked reads, got {src.ReadCalls}.");
        }

        // Read back synchronously on one thread via ReadStreamAsync in 64 KiB chunks and measure exact thread allocations.
        long readTotal = 0;
        var buf = new byte[64 * 1024];
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        await using (var dst = await disk.ReadStreamAsync("large.bin"))
        {
            Assert.NotNull(dst);
            int n;
            while ((n = dst.Read(buf, 0, buf.Length)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    if (buf[i] != (byte)((readTotal + i) & 0xFF))
                        Assert.Fail($"Byte mismatch at offset {readTotal + i}");
                }
                readTotal += n;
            }
        }
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Assert.Equal(totalBytes, readTotal);
        Assert.Equal(totalBytes, await disk.SizeAsync("large.bin"));
        // Synchronous 32 MiB streaming read on a single thread must allocate < 1 MiB (no whole-file buffering).
        Assert.True(allocDelta < 1024 * 1024, $"Expected single-thread read allocations < 1 MiB, got {allocDelta:N0} bytes.");
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task S3Disk_Streams12MiBMultipartUpload_AndStreamsReadBack_AgainstMinio()
    {
        const long totalBytes = 24L * 1024 * 1024; // 24 MiB -> 5 multipart parts (5+5+5+5+4 MiB)
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        var disk = env.Disk;

        // Compute expected SHA-256 while streaming
        string expectedSha256;
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var chunk = new byte[64 * 1024];
            long pos = 0;
            while (pos < totalBytes)
            {
                var len = (int)Math.Min(chunk.Length, totalBytes - pos);
                for (var i = 0; i < len; i++) chunk[i] = (byte)((pos + i) & 0xFF);
                hasher.AppendData(chunk, 0, len);
                pos += len;
            }
            expectedSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
        }

        await using (var src = new SyntheticPatternStream(totalBytes))
        {
            Assert.True(await disk.WriteStreamAsync("multipart.bin", src));
            // Verify stream was read in bounded chunks (<= 5 MiB per read call), never buffered in a single 24 MiB read.
            Assert.True(src.MaxReadChunk <= 5 * 1024 * 1024, $"Max read chunk was {src.MaxReadChunk:N0} bytes.");
            Assert.True(src.ReadCalls >= 5, $"Expected at least 5 chunked reads, got {src.ReadCalls}.");
        }

        Assert.Equal(totalBytes, await disk.SizeAsync("multipart.bin"));

        // S3/MinIO multipart uploads produce an ETag ending in "-<partCount>" (5 parts for 24 MiB at 5 MiB/part).
        var head = await env.Client.GetObjectMetadataAsync(env.Bucket, "multipart.bin");
        Assert.Contains("-5", head.ETag);

        // Stream back and verify SHA-256 without buffering the 24 MiB object.
        var actualSha256 = await disk.ChecksumAsync("multipart.bin", "sha256");
        Assert.Equal(expectedSha256, actualSha256);
    }

    private sealed class SyntheticPatternStream(long length) : Stream
    {
        private long _pos;
        public int MaxReadChunk { get; private set; }
        public int ReadCalls { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false; // Force streaming / multipart path
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= length) return 0;
            var toWrite = (int)Math.Min(count, length - _pos);
            ReadCalls++;
            if (toWrite > MaxReadChunk) MaxReadChunk = toWrite;
            for (var i = 0; i < toWrite; i++)
                buffer[offset + i] = (byte)((_pos + i) & 0xFF);
            _pos += toWrite;
            return toWrite;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= length) return ValueTask.FromResult(0);
            var span = buffer.Span;
            var toWrite = (int)Math.Min(span.Length, length - _pos);
            ReadCalls++;
            if (toWrite > MaxReadChunk) MaxReadChunk = toWrite;
            for (var i = 0; i < toWrite; i++)
                span[i] = (byte)((_pos + i) & 0xFF);
            _pos += toWrite;
            return ValueTask.FromResult(toWrite);
        }
    }
}
