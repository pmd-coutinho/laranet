using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using LaraNet.Storage;
using Microsoft.Extensions.DependencyInjection;

// M20 Native AOT proof, extended after review findings 33 and 38: the native binary (invariant globalization) must
// behave exactly like the JIT tests on paths, file names, signed local URLs with ranges, presigned S3 PUTs, the
// symlink containment primitive and the S3 multipart and append paths. Every check throws on a mismatch.
var minioEndpoint = Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_ENDPOINT") ?? "http://127.0.0.1:19700";
var minioKey = Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_KEY") ?? "minioadmin";
var minioSecret = Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_SECRET") ?? "minioadmin";
var bucket = "aot-m20-" + Guid.NewGuid().ToString("N")[..10];
var tempRoot = Path.Combine(Path.GetTempPath(), "laranet-aot-m20-" + Guid.NewGuid().ToString("N")[..8]);
var localRoot = Path.Combine(tempRoot, "local");
var outside = Path.Combine(tempRoot, "outside");
Directory.CreateDirectory(localRoot);
Directory.CreateDirectory(outside);
File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside the root");
const string AppKeyValue = "base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

void Check(bool condition, string what)
{
    if (!condition)
        throw new Exception("AOT storage proof failed: " + what);
    Console.WriteLine("ok   " + what);
}

async Task Throws<T>(Func<Task> action, string what) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        Console.WriteLine("ok   " + what);
        return;
    }
    throw new Exception("AOT storage proof failed (no " + typeof(T).Name + "): " + what);
}

var s3Config = new AmazonS3Config
{
    ServiceURL = minioEndpoint,
    ForcePathStyle = true,
    AuthenticationRegion = "us-east-1",
    UseHttp = minioEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
};
using var adminClient = new AmazonS3Client(new BasicAWSCredentials(minioKey, minioSecret), s3Config);
await adminClient.PutBucketAsync(new PutBucketRequest { BucketName = bucket });

int port;
using (var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
{
    listener.Start();
    port = ((IPEndPoint)listener.LocalEndpoint).Port;
}

try
{
    var app = Application.Configure()
        .WithServices(services =>
        {
            services.AddWeb();
            services.AddSingleton(new AppKey(AppKeyValue, []));
            services.AddSignedUrls($"http://127.0.0.1:{port}");
            services.AddStorage(storage =>
            {
                storage.Default = "local";
                storage.AddLocal("local", o => { o.Root = localRoot; o.Serve = true; o.Throw = true; });
                storage.AddS3("s3", o =>
                {
                    o.Key = minioKey;
                    o.Secret = minioSecret;
                    o.Region = "us-east-1";
                    o.Bucket = bucket;
                    o.Endpoint = minioEndpoint;
                    o.UsePathStyleEndpoint = true;
                    o.Throw = true;
                });
            });
        })
        .WithRoutes(routes => routes.Map(router =>
        {
            router.Get("/serve-s3", (svc, _) =>
                new ValueTask<Response>(svc.GetRequiredService<IStorageManager>().Disk("s3").ResponseAsync("cloud.txt")));
        }))
        .Build();

    await using (app)
    {
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var local = storage.Disk("local");
        var s3 = storage.Disk("s3");

        // 1. Local driver: write, read, JSON.
        await local.PutAsync("hello.txt", "Hello from Native AOT local!");
        Check(await local.GetStringAsync("hello.txt") == "Hello from Native AOT local!", "local write and read");
        await local.PutAsync("meta.json", "{\"driver\":\"local\",\"ok\":true}");
        var meta = await local.JsonAsync("meta.json", AotStorageJsonContext.Default.AotStorageMeta);
        Check(meta is { Driver: "local", Ok: true }, "local source-generated JSON");

        // 2. Finding 33: paths and names do not depend on ICU. Keys are byte-literal (distinct files on
        //    normalization-sensitive filesystems, one file on normalization-insensitive ones such as APFS — see D14),
        //    full-width dots are rejected, and the ASCII fallback name keeps "cafe".
        const string nfcName = "caf\u00E9.txt";
        const string nfdName = "cafe\u0301.txt";
        var normProbeNfc = Path.Combine(tempRoot, "norm-probe-\u00E9.txt");
        var normProbeNfd = Path.Combine(tempRoot, "norm-probe-e\u0301.txt");
        File.WriteAllText(normProbeNfc, "probe");
        var normalizationInsensitive = File.Exists(normProbeNfd);
        File.Delete(normProbeNfc);

        await local.PutAsync(nfcName, "composed");
        await local.PutAsync(nfdName, "decomposed");
        if (normalizationInsensitive)
        {
            Check(await local.GetStringAsync(nfcName) == "decomposed" && await local.GetStringAsync(nfdName) == "decomposed",
                "NFC and NFD names resolve to the same file on a normalization-insensitive filesystem (D14)");
        }
        else
        {
            Check(await local.GetStringAsync(nfcName) == "composed" && await local.GetStringAsync(nfdName) == "decomposed",
                "NFC and NFD names are distinct keys");
        }
        await Throws<StoragePathTraversalException>(() => local.GetAsync("\uFF0E\uFF0E/test"), "full-width dot pair rejected");
        await Throws<StoragePathTraversalException>(() => local.GetAsync("\u2024\u2024/x"), "one-dot-leader pair rejected");
        await Throws<StoragePathTraversalException>(() => local.GetAsync("\u2025/x"), "two-dot leader rejected");
        await Throws<StoragePathTraversalException>(() => local.PutAsync("a\uFF0Fb", "nope"), "full-width solidus rejected");
        Check(ContentDispositionFormatter.Format("inline", "café.txt") == "inline; filename=cafe.txt; filename*=utf-8''caf%C3%A9.txt",
            "Content-Disposition ASCII fallback (café → cafe)");

        // 3. Blockers 1–4: the trusted-handle primitive under Native AOT. A link inside the root is never followed.
        File.CreateSymbolicLink(Path.Combine(localRoot, "escape.txt"), Path.Combine(outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(localRoot, "escape-dir"), outside);
        await Throws<StoragePathTraversalException>(() => local.GetAsync("escape.txt"), "file link not followed");
        await Throws<StoragePathTraversalException>(() => local.GetAsync("escape-dir/secret.txt"), "directory link not followed");
        await Throws<StoragePathTraversalException>(() => local.PutAsync("escape-dir/new.txt", "x"), "write through a link refused");
        var all = await local.AllFilesAsync();
        Check(!all.Any(f => f.StartsWith("escape", StringComparison.Ordinal)), "listings skip links");
        Check(File.ReadAllText(Path.Combine(outside, "secret.txt")) == "outside the root" && !File.Exists(Path.Combine(outside, "new.txt")),
            "nothing outside the root changed");

        // 4. S3 driver: write, read, presigned GET, multipart, ETag checksum, byte-preserving append, directory marker.
        await s3.PutAsync("cloud.txt", "Hello from Native AOT S3!");
        Check(await s3.GetStringAsync("cloud.txt") == "Hello from Native AOT S3!", "s3 write and read");
        using var http = new HttpClient();
        var presigned = s3.TemporaryUrl("cloud.txt", DateTimeOffset.UtcNow.AddMinutes(5));
        Check(presigned.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", StringComparison.Ordinal), "presigned GET is SigV4");
        using (var s3Http = await http.GetAsync(presigned))
            Check(s3Http.StatusCode == HttpStatusCode.OK && await s3Http.Content.ReadAsStringAsync() == "Hello from Native AOT S3!", "presigned GET answers");
        await Throws<ArgumentOutOfRangeException>(() => Task.FromResult(s3.TemporaryUrl("cloud.txt", DateTimeOffset.UtcNow.AddDays(8))), "8-day presign refused");

        var upload = s3.TemporaryUploadUrl("upload.txt", DateTimeOffset.UtcNow.AddMinutes(5),
            new Dictionary<string, string> { ["Content-Type"] = "text/plain", ["Content-Length"] = "3" });
        async Task<HttpStatusCode> Put(string body, string type)
        {
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.ContentType = new MediaTypeHeaderValue(type);
            using var resp = await http.PutAsync(upload.Url, content);
            return resp.StatusCode;
        }
        Check(await Put("toolong", "text/plain") != HttpStatusCode.OK, "presigned PUT refuses another length");
        Check(await Put("abc", "text/plain") == HttpStatusCode.OK && await s3.GetStringAsync("upload.txt") == "abc", "presigned PUT with the bound headers");

        await s3.WriteStreamAsync("multi.bin", new NonSeekableStream(17 * 1024 * 1024));
        Check((await s3.ChecksumAsync("multi.bin"))?.EndsWith("-4", StringComparison.Ordinal) == true, "multipart upload (ETag -4)");
        await s3.PutAsync("bin", new byte[] { 0xFF });
        await s3.AppendAsync("bin", "B", "|");
        Check((await s3.GetAsync("bin"))!.SequenceEqual(new byte[] { 0xFF, 0x7C, 0x42 }), "s3 append preserves bytes");
        Check(await s3.MakeDirectoryAsync("empty") && (await s3.DirectoriesAsync()).Contains("empty"), "s3 directory marker lists");

        // 5. Live Kestrel: signed local URL (single range, sandbox headers, tampering) and an S3 range bound to one ETag.
        using var cts = new CancellationTokenSource();
        var serverTask = app.RunAsync(port, cts.Token);
        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var probe = new System.Net.Sockets.TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port);
                break;
            }
            catch (System.Net.Sockets.SocketException)
            {
                await Task.Delay(50);
            }
        }

        var signed = local.TemporaryUrl("hello.txt", DateTimeOffset.UtcNow.AddMinutes(5));
        Check(signed.Contains("expires=", StringComparison.Ordinal) && signed.Contains("signature=", StringComparison.Ordinal) && !signed.Contains("disk=", StringComparison.Ordinal), "local temporary URL carries expires and signature without disk=");
        using (var full = await http.GetAsync(signed))
        {
            Check(full.StatusCode == HttpStatusCode.OK && await full.Content.ReadAsStringAsync() == "Hello from Native AOT local!", "signed local URL serves");
            Check(full.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.Single().Contains("sandbox", StringComparison.Ordinal), "sandbox CSP sent");
            Check(full.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Single() == "nosniff", "nosniff sent");
        }
        using (var rangeReq = new HttpRequestMessage(HttpMethod.Get, signed))
        {
            rangeReq.Headers.TryAddWithoutValidation("Range", "bytes=0-4");
            using var ranged = await http.SendAsync(rangeReq);
            Check(ranged.StatusCode == HttpStatusCode.PartialContent && await ranged.Content.ReadAsStringAsync() == "Hello", "signed local URL honours one range");
        }
        using (var multiReq = new HttpRequestMessage(HttpMethod.Get, signed))
        {
            multiReq.Headers.TryAddWithoutValidation("Range", "bytes=0-1,3-4");
            using var multi = await http.SendAsync(multiReq);
            Check(multi.StatusCode == HttpStatusCode.OK, "several ranges get the full 200");
        }
        using (var tampered = await http.GetAsync(signed.Replace("hello.txt", "meta.json", StringComparison.Ordinal)))
            Check(tampered.StatusCode == HttpStatusCode.Forbidden, "a signature for another key is refused");

        using (var s3Range = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/serve-s3"))
        {
            s3Range.Headers.TryAddWithoutValidation("Range", "bytes=0-4");
            using var s3Resp = await http.SendAsync(s3Range);
            Check(s3Resp.StatusCode == HttpStatusCode.PartialContent && await s3Resp.Content.ReadAsStringAsync() == "Hello", "S3 response range");
        }

        cts.Cancel();
        try { await serverTask; } catch (OperationCanceledException) { }
    }

    Console.WriteLine("Storage AOT proof OK (paths without ICU, link containment, local signed URL + ranges, S3 presigned GET/PUT, multipart, append, Kestrel serve).");
}
finally
{
    var list = await adminClient.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket });
    if (list.S3Objects is { Count: > 0 })
        await adminClient.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = bucket, Objects = list.S3Objects.Select(o => new KeyVersion { Key = o.Key }).ToList() });
    await adminClient.DeleteBucketAsync(bucket);
    Directory.Delete(tempRoot, recursive: true);
}

internal sealed record AotStorageMeta(string Driver, bool Ok);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AotStorageMeta))]
internal sealed partial class AotStorageJsonContext : JsonSerializerContext;

/// <summary>A forward-only stream of zero bytes, so the S3 driver must use a multipart upload.</summary>
internal sealed class NonSeekableStream(long length) : Stream
{
    private long _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _read; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        var n = (int)Math.Min(buffer.Length, length - _read);
        buffer[..n].Clear();
        _read += n;
        return n;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
