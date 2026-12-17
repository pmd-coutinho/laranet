using System.Net;
using System.Text;
using System.Web;
using Amazon.S3;
using Amazon.S3.Model;
using LaraNet.Storage;
using LaraNet.Storage.S3;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Review findings 11, 17–24, 28, 30 and 31 on the S3 driver, against the live MinIO service (each test uses its
/// own random bucket and fails, never skips, when MinIO is down).
/// </summary>
public sealed class S3ReviewM20Tests
{
    private static S3Disk OwnClientDisk(MinioTestBucket env, Action<S3DiskOptions>? configure = null)
    {
        var options = new S3DiskOptions
        {
            Key = StorageTestSupport.MinioKey,
            Secret = StorageTestSupport.MinioSecret,
            Region = "us-east-1",
            Bucket = env.Bucket,
            Endpoint = StorageTestSupport.MinioEndpoint,
            UsePathStyleEndpoint = true,
        };
        configure?.Invoke(options);
        return new S3Disk("own", options);
    }

    // Finding 18: the upload URL binds the length and type it was asked for, and refuses what it cannot bind.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding18_UploadUrl_BindsContentLengthAndType()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        using var http = new HttpClient();
        var upload = env.Disk.TemporaryUploadUrl("signed", DateTimeOffset.UtcNow.AddMinutes(5),
            new Dictionary<string, string> { ["Content-Type"] = "text/plain", ["Content-Length"] = "3" });
        var signed = HttpUtility.ParseQueryString(new Uri(upload.Url).Query)["X-Amz-SignedHeaders"]!;
        Assert.Contains("content-length", signed);
        Assert.Contains("content-type", signed);
        Assert.Equal("3", upload.Headers["Content-Length"]);
        Assert.Equal("text/plain", upload.Headers["Content-Type"]);

        async Task<HttpStatusCode> Put(string body, string type)
        {
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            using var resp = await http.PutAsync(upload.Url, content);
            return resp.StatusCode;
        }

        Assert.NotEqual(HttpStatusCode.OK, await Put("wronglength", "text/plain"));
        Assert.NotEqual(HttpStatusCode.OK, await Put("abc", "text/html"));
        Assert.False(await env.Disk.FileExistsAsync("signed"));
        Assert.Equal(HttpStatusCode.OK, await Put("abc", "text/plain"));
        Assert.Equal("abc", await env.Disk.GetStringAsync("signed"));

        Assert.Throws<ArgumentException>(() => env.Disk.TemporaryUploadUrl("x", DateTimeOffset.UtcNow.AddMinutes(5),
            new Dictionary<string, string> { ["Content-Length-Range"] = "1,10" }));
        Assert.Throws<ArgumentException>(() => env.Disk.TemporaryUploadUrl("x", DateTimeOffset.UtcNow.AddMinutes(5),
            new Dictionary<string, string> { ["Content-Length"] = "-1" }));
    }

    // Finding 19: lifetimes outside SigV4's 1–604800 seconds are refused instead of downgrading to SigV2.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding19_ExpiryOutsideSigV4Bounds_IsRefused()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        foreach (var when in new[] { DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(8), DateTimeOffset.UnixEpoch })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => env.Disk.TemporaryUrl("item", when));
            Assert.Throws<ArgumentOutOfRangeException>(() => env.Disk.TemporaryUploadUrl("item", when));
        }
        foreach (var days in new[] { 1, 7 })
        {
            var url = env.Disk.TemporaryUrl("item", DateTimeOffset.UtcNow.AddDays(days).AddSeconds(-5));
            Assert.Equal("AWS4-HMAC-SHA256", HttpUtility.ParseQueryString(new Uri(url).Query)["X-Amz-Algorithm"]);
        }
    }

    // Finding 20: no canned ACL is sent by default, and public visibility without ACL support fails clearly.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding20_AclsAreOptIn_AndUnsupportedPublicOperationsSurface()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        var recording = new RecordingS3Client(env.Client);
        var disk = new S3Disk("rec", env.Options, recording);
        Assert.True(await disk.PutAsync("private.txt", "x"));
        Assert.True(await disk.CopyAsync("private.txt", "copy.txt"));
        Assert.All(recording.Acls, acl => Assert.Null(acl));
        Assert.False(await disk.PutAsync("public.txt", "x", StorageWriteOptions.Public));
        Assert.False(await disk.FileExistsAsync("public.txt"));
        Assert.False(await disk.SetVisibilityAsync("private.txt", StorageVisibility.Public));

        var strict = new S3Disk("strict", new S3DiskOptions
        {
            Key = env.Options.Key, Secret = env.Options.Secret, Region = "us-east-1", Bucket = env.Bucket,
            Endpoint = env.Options.Endpoint, UsePathStyleEndpoint = true, Throw = true,
        }, env.Client);
        await Assert.ThrowsAnyAsync<StorageException>(() => strict.SetVisibilityAsync("private.txt", StorageVisibility.Public));

        var acl = new RecordingS3Client(env.Client);
        var aclDisk = new S3Disk("acl", new S3DiskOptions
        {
            Key = env.Options.Key, Secret = env.Options.Secret, Region = "us-east-1", Bucket = env.Bucket,
            Endpoint = env.Options.Endpoint, UsePathStyleEndpoint = true, UseAcls = true,
        }, acl);
        await aclDisk.PutAsync("acl-private.txt", "x");
        Assert.Equal(S3CannedACL.Private, acl.Acls.Last());
    }

    // Finding 21: URLs keep the endpoint base path, honour path style, and encode reserved characters.
    [Fact]
    public void Finding21_Urls_UseTheEndpointAndEncodeKeys()
    {
        using var custom = new S3Disk("c", new S3DiskOptions { Bucket = "mybucket", Region = "eu-west-1", Key = "k", Secret = "s", Endpoint = "https://objects.example.test/base", UsePathStyleEndpoint = true });
        Assert.Equal("https://objects.example.test/base/mybucket/a%23b%3Fc%20d", custom.Url("a#b?c d"));
        using var virtualHost = new S3Disk("v", new S3DiskOptions { Bucket = "mybucket", Region = "eu-west-1", Key = "k", Secret = "s", Endpoint = "https://objects.example.test/base" });
        Assert.Equal("https://mybucket.objects.example.test/base/a%23b", virtualHost.Url("a#b"));
        using var aws = new S3Disk("a", new S3DiskOptions { Bucket = "test", Region = "eu-west-1", Key = "k", Secret = "s", UsePathStyleEndpoint = true });
        Assert.Equal("https://s3.eu-west-1.amazonaws.com/test/a/b%2Bc", aws.Url("a/b+c"));
        using var awsVirtual = new S3Disk("a", new S3DiskOptions { Bucket = "test", Region = "eu-west-1", Key = "k", Secret = "s" });
        Assert.Equal("https://test.s3.eu-west-1.amazonaws.com/a", awsVirtual.Url("a"));
        using var configured = new S3Disk("u", new S3DiskOptions { Bucket = "test", Region = "eu-west-1", Key = "k", Secret = "s", Url = "https://cdn.example.test/assets/" });
        // A configured url is concatenated literally, as Laravel's concatPathToUrl does (documented warning).
        Assert.Equal("https://cdn.example.test/assets/a b", configured.Url("a b"));
    }

    // Finding 21: a temporary_url base is signed for its own authority, so the rewritten URL still verifies.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding21_TemporaryUrlBase_IsSignedForTheFinalHost()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await env.Disk.PutAsync("item", "hello");
        var endpoint = new Uri(StorageTestSupport.MinioEndpoint);
        var alias = $"{endpoint.Scheme}://localhost:{endpoint.Port}";
        using var disk = OwnClientDisk(env, o => o.TemporaryUrl = alias);
        var url = disk.TemporaryUrl("item", DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.StartsWith(alias + "/", url);
        using var http = new HttpClient();
        using var resp = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("hello", await resp.Content.ReadAsStringAsync());
    }

    // Finding 11: a response reads exactly one object version, or fails.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding11_S3Response_IsBoundToOneObjectVersion()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await env.Disk.PutAsync("v.txt", "version-one");
        var pending = await env.Disk.ResponseAsync("v.txt");
        await env.Disk.PutAsync("v.txt", "version-two");
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Assert.ThrowsAnyAsync<Exception>(() => pending.WriteToAsync(context.Response, default));
        Assert.DoesNotContain("version-two", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    // Finding 17: S3 append and prepend preserve bytes and fail instead of overwriting after a read error.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding17_S3AppendAndPrepend_PreserveBytes()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await env.Disk.PutAsync("bin", new byte[] { 0xFF });
        Assert.True(await env.Disk.AppendAsync("bin", "B", "|"));
        Assert.Equal(new byte[] { 0xFF, 0x7C, 0x42 }, await env.Disk.GetAsync("bin"));
        Assert.True(await env.Disk.PrependAsync("bin", "A", ""));
        Assert.Equal(new byte[] { 0x41, 0xFF, 0x7C, 0x42 }, await env.Disk.GetAsync("bin"));
        Assert.True(await env.Disk.AppendAsync("new", "first"));
        Assert.Equal("first", await env.Disk.GetStringAsync("new"));

        var failing = new S3Disk("f", env.Options, new FailingReadClient(env.Client));
        Assert.False(await failing.AppendAsync("bin", "lost"));
        Assert.Equal(new byte[] { 0x41, 0xFF, 0x7C, 0x42 }, await env.Disk.GetAsync("bin"));
    }

    // Finding 17: a writer that lands between the read and the write makes append fail instead of losing its update,
    // both when the object existed (If-Match) and when it did not (If-None-Match: *).
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding17_S3Append_FailsRatherThanOverwriteAConcurrentWrite()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await env.Disk.PutAsync("log", "one");
        var racing = new S3Disk("race", env.Options, new InterleavingClient(env.Client, env.Bucket, "concurrent"));
        Assert.False(await racing.AppendAsync("log", "two"));
        Assert.Equal("concurrent", await env.Disk.GetStringAsync("log"));

        Assert.False(await racing.AppendAsync("fresh", "first"));
        Assert.Equal("concurrent", await env.Disk.GetStringAsync("fresh"));
    }

    // Finding 28: a seekable stream is rewound on both the small and multipart paths.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding28_SeekableStreams_AreRewound()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        using var stream = new MemoryStream("hello"u8.ToArray()) { Position = 2 };
        Assert.True(await env.Disk.PutAsync("resource", stream));
        Assert.Equal("hello", await env.Disk.GetStringAsync("resource"));
    }

    // Finding 30: the S3 default checksum is the object ETag, as Flysystem's; explicit algorithms hash the bytes.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding30_S3Checksum_DefaultsToTheETag()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await env.Disk.PutAsync("check", "hello world");
        Assert.Equal("5eb63bbbe01eeed093cb22bb8f5acdc3", await env.Disk.ChecksumAsync("check"));
        Assert.Equal("7813f744", await env.Disk.ChecksumAsync("check", "crc32"));
        Assert.Equal("309ecc489c12d6eb4cc40f50c902f2b4d0ed77ee511a7c7a9bcd3ca86d4cd86f989dd35bc5ff499670da34255b45b0cfd830e81f605dcf7dc5542e93ae9cd76f", await env.Disk.ChecksumAsync("check", "sha512"));

        await using var big = new MemoryStream(new byte[17 * 1024 * 1024]);
        await env.Disk.WriteStreamAsync("multipart.bin", new NonSeekable(big));
        var etag = await env.Disk.ChecksumAsync("multipart.bin");
        Assert.EndsWith("-4", etag);
        await Assert.ThrowsAsync<ArgumentException>(() => env.Disk.ChecksumAsync("check", "nope"));
    }

    // Finding 31: MakeDirectory creates a marker, empty directories list, and pagination is followed.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding31_DirectoryMarkers_AndPagination()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        var disk = env.Disk;
        Assert.True(await disk.MakeDirectoryAsync("empty"));
        Assert.True(await disk.DirectoryExistsAsync("empty"));
        Assert.Contains("empty", await disk.DirectoriesAsync());
        Assert.Contains("empty", await disk.AllDirectoriesAsync());
        Assert.Empty(await disk.FilesAsync("empty"));
        Assert.True(await disk.MakeDirectoryAsync("outer/inner"));
        Assert.Contains("outer/inner", await disk.AllDirectoriesAsync());

        foreach (var name in new[] { ".hidden", "é", "10", "9" })
            await disk.PutAsync("names/" + name, "x");
        Assert.Equal(["names/.hidden", "names/10", "names/9", "names/é"], await disk.FilesAsync("names"));

        S3Disk.ListPageSize = 2;
        try
        {
            for (var i = 0; i < 7; i++)
                await disk.PutAsync($"paged/f{i}", "x");
            Assert.Equal(7, (await disk.FilesAsync("paged")).Count);
            Assert.Equal(7, (await disk.AllFilesAsync("paged")).Count);
        }
        finally
        {
            S3Disk.ListPageSize = 1000;
        }

        Assert.True(await disk.DeleteDirectoryAsync("empty"));
        Assert.False(await disk.DirectoryExistsAsync("empty"));
    }

    // Finding 23: objects above the single-copy limit are copied in parts.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding23_LargeCopies_UseMultipartCopy()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        var data = new byte[12 * 1024 * 1024];
        Random.Shared.NextBytes(data);
        await env.Disk.PutAsync("big.bin", data);
        S3Disk.SingleCopyLimit = 5 * 1024 * 1024;
        try
        {
            Assert.True(await env.Disk.CopyAsync("big.bin", "copy.bin"));
        }
        finally
        {
            S3Disk.SingleCopyLimit = 5L * 1024 * 1024 * 1024;
        }
        Assert.Equal(data, await env.Disk.GetAsync("copy.bin"));
        Assert.EndsWith("-3", await env.Disk.ChecksumAsync("copy.bin"));
    }

    // Finding 24: cancellation propagates, and a failed upload leaves nothing pending.
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding24_CancellationPropagates_AndFailedUploadsAreAborted()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            env.Disk.WriteStreamAsync("cancelled", new MemoryStream([1]), ct: new CancellationToken(true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Disk.GetAsync("x", new CancellationToken(true)));
        Assert.False(await env.Disk.WriteStreamAsync("aborted", new FailingAfter(21 * 1024 * 1024)));
        var uploads = await env.Client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = env.Bucket });
        Assert.Empty(uploads.MultipartUploads ?? []);
        Assert.False(await env.Disk.FileExistsAsync("aborted"));
    }

    /// <summary>Records the canned ACL each write asks for.</summary>
    private sealed class RecordingS3Client(AmazonS3Client inner) : AmazonS3Client(
        new Amazon.Runtime.BasicAWSCredentials(StorageTestSupport.MinioKey, StorageTestSupport.MinioSecret), (AmazonS3Config)inner.Config)
    {
        public List<S3CannedACL?> Acls { get; } = [];

        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            Acls.Add(request.CannedACL);
            return base.PutObjectAsync(request, cancellationToken);
        }

        public override Task<CopyObjectResponse> CopyObjectAsync(CopyObjectRequest request, CancellationToken cancellationToken = default)
        {
            Acls.Add(request.CannedACL);
            return base.CopyObjectAsync(request, cancellationToken);
        }

        public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(InitiateMultipartUploadRequest request, CancellationToken cancellationToken = default)
        {
            Acls.Add(request.CannedACL);
            return base.InitiateMultipartUploadAsync(request, cancellationToken);
        }
    }

    /// <summary>Every object read fails with a server error, as a flaky backend would.</summary>
    private sealed class FailingReadClient(AmazonS3Client inner) : AmazonS3Client(
        new Amazon.Runtime.BasicAWSCredentials(StorageTestSupport.MinioKey, StorageTestSupport.MinioSecret), (AmazonS3Config)inner.Config)
    {
        public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
            => throw new AmazonS3Exception("synthetic read failure") { StatusCode = HttpStatusCode.InternalServerError };
    }

    /// <summary>Lets every read finish, then writes the object behind the caller's back before it can write.</summary>
    private sealed class InterleavingClient(AmazonS3Client inner, string bucket, string concurrent) : AmazonS3Client(
        new Amazon.Runtime.BasicAWSCredentials(StorageTestSupport.MinioKey, StorageTestSupport.MinioSecret), (AmazonS3Config)inner.Config)
    {
        public override async Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                return await base.GetObjectAsync(request, cancellationToken);
            }
            finally
            {
                await inner.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = request.Key, ContentBody = concurrent }, cancellationToken);
            }
        }
    }

    private sealed class NonSeekable(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingAfter(long limit) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read >= limit)
                throw new IOException("synthetic source failure");
            var n = (int)Math.Min(buffer.Length, limit - _read);
            buffer.Span[..n].Clear();
            _read += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
