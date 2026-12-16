using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed class StorageResponsesAndUrlsM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-http-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    private TestApplication CreateApp(TimeProvider? clock = null)
    {
        var builder = Application.Configure()
            .WithServices(s =>
            {
                if (clock is not null)
                    s.AddSingleton(clock);
                s.AddWeb();
                s.AddSingleton(new AppKey("base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", []));
                s.AddSignedUrls("http://localhost");
                s.AddStorage(storage =>
                {
                    storage.AddLocal("local", o => { o.Root = _root; o.Serve = true; });
                    storage.AddPublic("public", o => { o.Root = _root; o.Url = "https://cdn.example.com/storage"; });
                });
            })
            .WithRoutes(routes => routes.Map(router =>
            {
                router.Get("/inline/{name}", (svc, req) =>
                    new ValueTask<LaraNet.Core.Http.Response>(svc.GetRequiredService<IStorageManager>().ResponseAsync(req.RouteParam("name")!)));
                router.Get("/download/{name}", (svc, req) =>
                    new ValueTask<LaraNet.Core.Http.Response>(svc.GetRequiredService<IStorageManager>().DownloadAsync(req.RouteParam("name")!, "custom report.txt")));
            }));

        return TestApplication.Create(builder);
    }

    [Fact]
    public async Task Response_Download_Conditional_And_Rfc9110_Ranges()
    {
        await using var app = CreateApp();
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var payload = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ"; // 36 bytes
        await storage.PutAsync("alpha.txt", payload);

        // 1. Full 200 GET
        var full = await app.GetAsync("/inline/alpha.txt");
        full.AssertOk()
            .AssertHeader("Accept-Ranges", "bytes")
            .AssertHeader("Content-Disposition", "inline; filename=alpha.txt");
        Assert.Equal(payload, full.Content);
        var etag = full.Header("ETag")!;
        var lastMod = full.Header("Last-Modified")!;
        // A local file has no version or digest, so its validator is weak (review finding 11).
        Assert.StartsWith("W/\"", etag);

        // 2. Download disposition
        var dl = await app.GetAsync("/download/alpha.txt");
        dl.AssertOk().AssertHeader("Content-Disposition", "attachment; filename=\"custom report.txt\"");

        // 3. Conditional If-None-Match -> 304
        var notMod = await app.GetAsync("/inline/alpha.txt", [new("If-None-Match", etag)]);
        notMod.AssertStatus(304);
        Assert.Empty(notMod.Content);

        // 4. Conditional If-Modified-Since -> 304
        var notModDate = await app.GetAsync("/inline/alpha.txt", [new("If-Modified-Since", lastMod)]);
        notModDate.AssertStatus(304);

        // 5. Single byte range (closed, open-ended, suffix)
        var r1 = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=0-9")]);
        r1.AssertStatus(206).AssertHeader("Content-Range", "bytes 0-9/36");
        Assert.Equal("0123456789", r1.Content);

        var r2 = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=30-")]);
        r2.AssertStatus(206).AssertHeader("Content-Range", "bytes 30-35/36");
        Assert.Equal("UVWXYZ", r2.Content);

        var r3 = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=-6")]);
        r3.AssertStatus(206).AssertHeader("Content-Range", "bytes 30-35/36");
        Assert.Equal("UVWXYZ", r3.Content);

        // 6. Multiple byte ranges -> the full 200, as Symfony's BinaryFileResponse (one range only, review finding 10)
        var multi = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=0-3, 10-13")]);
        multi.AssertOk();
        Assert.Equal(payload, multi.Content);

        // 7. Unsatisfiable range -> 416
        var unsat = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=500-600")]);
        unsat.AssertStatus(416).AssertHeader("Content-Range", "bytes */36");

        // 8. If-Range needs a strong validator (RFC 9110 §13.1.5): the weak local ETag gives the full 200, and so does a
        // mismatched one; an exact Last-Modified date that has settled (at least a second old) allows the range.
        var ifRangeEtag = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=0-4"), new("If-Range", etag)]);
        ifRangeEtag.AssertOk();
        Assert.Equal(payload, ifRangeEtag.Content);

        File.SetLastWriteTimeUtc(Path.Combine(_root, "alpha.txt"), DateTime.UtcNow.AddHours(-1));
        var settled = (await app.GetAsync("/inline/alpha.txt")).Header("Last-Modified")!;
        var ifRangeOk = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=0-4"), new("If-Range", settled)]);
        ifRangeOk.AssertStatus(206);
        Assert.Equal("01234", ifRangeOk.Content);

        var ifRangeMiss = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=0-4"), new("If-Range", "\"stale\"")]);
        ifRangeMiss.AssertOk();
        Assert.Equal(payload, ifRangeMiss.Content);

        var ifRangeWeak = await app.GetAsync("/inline/alpha.txt", [new("Range", "bytes=0-4"), new("If-Range", etag)]);
        ifRangeWeak.AssertOk();
        Assert.Equal(payload, ifRangeWeak.Content);
    }

    [Fact]
    public async Task LocalSignedTemporaryUrl_ServesSingleAndNestedPaths_AndSupportsDownloadQuery()
    {
        await using var app = CreateApp();
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.PutAsync("secret.txt", "top-secret");
        await storage.PutAsync("nested/dir/doc.txt", "nested-secret");

        var singleUrl = storage.TemporaryUrl("secret.txt", DateTimeOffset.UtcNow.AddMinutes(5));
        var singlePath = new Uri(singleUrl).PathAndQuery;
        var resp = await app.GetAsync(singlePath);
        resp.AssertOk().AssertHeader("Content-Disposition", "inline; filename=secret.txt");
        Assert.Equal("top-secret", resp.Content);

        // Nested multi-segment path served via StorageServeHandler
        var nestedUrl = storage.TemporaryUrl("nested/dir/doc.txt", DateTimeOffset.UtcNow.AddMinutes(5));
        var nestedPath = new Uri(nestedUrl).PathAndQuery;
        var nestedResp = await app.GetAsync(nestedPath);
        nestedResp.AssertOk().AssertHeader("Content-Disposition", "inline; filename=doc.txt");
        Assert.Equal("nested-secret", nestedResp.Content);

        // ?download switches disposition to attachment
        var dlUrl = storage.TemporaryUrl("nested/dir/doc.txt", DateTimeOffset.UtcNow.AddMinutes(5),
            new Dictionary<string, string> { ["download"] = "1" });
        var dlResp = await app.GetAsync(new Uri(dlUrl).PathAndQuery);
        dlResp.AssertOk().AssertHeader("Content-Disposition", "attachment; filename=doc.txt");

        // BuildTemporaryUrlsUsing override
        storage.BuildTemporaryUrlsUsing((p, exp, _) => $"https://custom.example.com/{p}?t={exp.ToUnixTimeSeconds()}");
        Assert.StartsWith("https://custom.example.com/secret.txt?t=", storage.TemporaryUrl("secret.txt", DateTimeOffset.UtcNow.AddMinutes(5)));

        // Local TemporaryUploadUrl throws NotSupportedException
        Assert.Throws<NotSupportedException>(() => storage.TemporaryUploadUrl("secret.txt", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task S3_ResponseAsync_SupportsByteRangeStreaming()
    {
        await using var minio = await StorageTestSupport.CreateMinioBucketAsync();
        await minio.Disk.PutAsync("range.txt", "0123456789abcdefghij");

        var builder = Application.Configure()
            .WithServices(s => s.AddSingleton<IStorageDisk>(minio.Disk))
            .WithRoutes(r => r.Map(router =>
                router.Get("/s3/{name}", (svc, req) =>
                    new ValueTask<LaraNet.Core.Http.Response>(svc.GetRequiredService<IStorageDisk>().ResponseAsync(req.RouteParam("name")!)))));

        await using var app = TestApplication.Create(builder);
        var resp = await app.WithHeader("Range", "bytes=10-14").GetAsync("/s3/range.txt");
        resp.AssertStatus(206).AssertHeader("Content-Range", "bytes 10-14/20");
        Assert.Equal("abcde", resp.Content);
    }
}
