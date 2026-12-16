using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Review findings 5, 6, 8, 9, 10, 11 and 12: signed local URLs identify one disk and one exact key, serve active
/// content the way Laravel's ServeFile does, fail closed on serving policy and expiry, and follow Symfony's
/// single-range BinaryFileResponse with RFC 9110 conditionals.
/// </summary>
public sealed class StorageServingM20Tests : IDisposable
{
    internal const string Key = "base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private readonly string _dir = StorageTestSupport.CreateTempDir("m20-serve-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_dir);

    private ApplicationBuilder Builder(string? root = null, Action<StorageOptions>? more = null, string host = "http://localhost")
        => Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddSingleton(new AppKey(Key, []));
            s.AddSignedUrls(host);
            s.AddStorage(o =>
            {
                o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; });
                o.AddLocal("two", v => { v.Root = Path.Combine(_dir, "two"); v.Serve = true; v.ServeRoutePrefix = "/files-two"; });
                o.AddScoped("tenant", "local", "tenant");
                more?.Invoke(o);
            });
        });

    private static string Relative(string url) => new Uri(url).PathAndQuery;

    /// <summary>Signs a relative URL the way hasValidRelativeSignature checks it, without any storage API.</summary>
    internal static string HandSign(string pathAndQuery)
    {
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Key), Encoding.UTF8.GetBytes(pathAndQuery)));
        return pathAndQuery + (pathAndQuery.Contains('?') ? "&" : "?") + "signature=" + signature;
    }

    // Finding 5: overlapping serve prefixes are refused when the app starts.
    [Fact]
    public void Finding05_OverlappingServePrefixes_AreRejected()
    {
        Assert.ThrowsAny<InvalidOperationException>(() =>
        {
            var services = new ServiceCollection();
            services.AddStorage(o =>
            {
                o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; });
                o.AddLocal("two", v => { v.Root = Path.Combine(_dir, "two"); v.Serve = true; v.ServeRoutePrefix = "/storage/two"; });
            });
        });
        Assert.ThrowsAny<InvalidOperationException>(() =>
        {
            var services = new ServiceCollection();
            services.AddStorage(o =>
            {
                o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; });
                o.AddLocal("two", v => { v.Root = Path.Combine(_dir, "two"); v.Serve = true; });
            });
        });
    }

    // Finding 5: each URL serves its own disk; GET and HEAD agree.
    [Fact]
    public async Task Finding05_SignedUrl_ServesOnlyItsOwnDisk_ForGetAndHead()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var local = storage.Disk("local");
        var two = storage.Disk("two");
        await local.PutAsync("two/path", "local-wrong");
        await local.PutAsync("two/nested/file", "local-wrong");
        await two.PutAsync("path", "two");
        await two.PutAsync("nested/file", "two-nested");
        var exp = app.Clock.GetUtcNow().AddMinutes(5);

        var twoPath = Relative(two.TemporaryUrl("path", exp));
        Assert.StartsWith("/files-two/path?", twoPath);
        Assert.Equal("two", (await app.GetAsync(twoPath)).AssertOk().Content);
        var head = await app.HeadAsync(twoPath);
        head.AssertOk();
        Assert.Equal("3", head.Header("Content-Length"));

        Assert.Equal("two-nested", (await app.GetAsync(Relative(two.TemporaryUrl("nested/file", exp)))).AssertOk().Content);
        Assert.Equal("local-wrong", (await app.GetAsync(Relative(local.TemporaryUrl("two/path", exp)))).AssertOk().Content);

        // The disk prefix is signed: moving a URL under another disk's prefix fails in both directions, and no disk= leaks into the URL.
        Assert.DoesNotContain("disk=", twoPath, StringComparison.Ordinal);
        var twoQuery = twoPath[twoPath.IndexOf('?')..];
        (await app.GetAsync("/storage/path" + twoQuery)).AssertStatus(403);
        var localPath = Relative(local.TemporaryUrl("two/path", exp));
        var localQuery = localPath[localPath.IndexOf('?')..];
        (await app.GetAsync("/files-two/two/path" + localQuery)).AssertStatus(403);

        // Passing a custom "disk" option does not redirect to another disk: the signed prefix owns the disk.
        var withDiskOpt = Relative(local.TemporaryUrl("two/path", exp, new Dictionary<string, string> { ["disk"] = "two" }));
        Assert.Equal("local-wrong", (await app.GetAsync(withDiskOpt)).AssertOk().Content);

        // On-demand Build() cannot set Serve = true (would otherwise sign URLs under a registered disk's prefix).
        Assert.Throws<InvalidOperationException>(() =>
            storage.Build(new LocalDiskOptions { Root = Path.Combine(_dir, "ondemand"), Serve = true }));

        // ServeRoutePrefix rejects dot and empty segments so normalized paths cannot collide with another disk.
        foreach (var badPrefix in new[] { "/other/../storage", "/storage/./x", "/storage//sub" })
        {
            var services = new ServiceCollection();
            Assert.Throws<InvalidOperationException>(() => services.AddStorage(s =>
                s.AddLocal("bad", o => { o.Root = Path.Combine(_dir, "bad"); o.Serve = true; o.ServeRoutePrefix = badPrefix; })));
        }
    }

    // Finding 6: options cannot replace the reserved route variables, on any disk or scope.
    [Theory]
    [InlineData("path")]
    [InlineData("expires")]
    [InlineData("signature")]
    [InlineData("upload")]
    public async Task Finding06_ReservedOptions_AreRefused(string reserved)
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var exp = app.Clock.GetUtcNow().AddMinutes(5);
        Assert.Throws<ArgumentException>(() => storage.Disk("tenant").TemporaryUrl("x", exp, new Dictionary<string, string> { [reserved] = "sibling/test" }));
        Assert.Throws<ArgumentException>(() => storage.Disk("local").TemporaryUrl("x", exp, new Dictionary<string, string> { [reserved] = "sibling/test" }));
    }

    public static TheoryData<string> LiteralKeys => new()
    {
        "a%20b", "a b", "100%", "a+b", "a#b", "a?b", "a&b=c", "café", "nested/my report.txt", "%2e%2e", "semi;colon", "x%2Fy",
    };

    // Finding 6: the key is decoded exactly once; a literal percent sequence names its own file.
    [Theory]
    [MemberData(nameof(LiteralKeys))]
    public async Task Finding06_LiteralKeys_RoundTripExactly_InProcess(string key)
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("a b", "space");
        await local.PutAsync(key, "key:" + key);
        var resp = await app.GetAsync(Relative(local.TemporaryUrl(key, app.Clock.GetUtcNow().AddMinutes(5))));
        resp.AssertOk();
        Assert.Equal("key:" + key, resp.Content);
    }

    // Finding 6: the same keys through a real Kestrel socket.
    [Fact]
    public async Task Finding06_LiteralKeys_RoundTripExactly_OverKestrel()
    {
        var port = FreePort();
        var host = "http://127.0.0.1:" + port;
        await using var app = Builder(host: host).Build();
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("a b", "space");
        foreach (var key in LiteralKeys)
            await local.PutAsync(key, "key:" + key);

        using var stop = new CancellationTokenSource();
        var serving = app.RunAsync(port, stop.Token);
        try
        {
            await WaitForPortAsync(port);
            using var http = new HttpClient();
            foreach (var key in LiteralKeys)
            {
                var url = local.TemporaryUrl(key, DateTimeOffset.UtcNow.AddMinutes(5));
                Assert.StartsWith(host + "/storage/", url);
                using var resp = await http.GetAsync(url);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("key:" + key, await resp.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            stop.Cancel();
            try { await serving; } catch (OperationCanceledException) { }
        }
    }

    // Finding 8: Laravel's ServeFile headers, nosniff, and active formats as attachments.
    [Theory]
    [InlineData("page.html", "<!DOCTYPE html><script>alert(1)</script>", "attachment")]
    [InlineData("image.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", "attachment")]
    [InlineData("note.txt", "plain words", "inline")]
    public async Task Finding08_SignedResponses_AreSandboxed_Uncached_AndActiveTypesDownload(string name, string body, string disposition)
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync(name, body);
        var resp = await app.GetAsync(Relative(local.TemporaryUrl(name, app.Clock.GetUtcNow().AddMinutes(5))));
        resp.AssertOk();
        var csp = resp.Header("Content-Security-Policy");
        Assert.NotNull(csp);
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("sandbox", csp);
        Assert.Contains("no-store", resp.Header("Cache-Control"));
        Assert.Contains("no-cache", resp.Header("Cache-Control"));
        Assert.Equal("nosniff", resp.Header("X-Content-Type-Options"));
        Assert.StartsWith(disposition + ";", resp.Header("Content-Disposition"));
    }

    // Finding 9: a disk with Serve false is never served, even with a correctly signed URL under its prefix.
    [Fact]
    public async Task Finding09_DiskWithServeFalse_IsNeverServed()
    {
        await using var app = TestApplication.Create(Builder(more: o =>
            o.AddLocal("hidden", v => { v.Root = Path.Combine(_dir, "hidden"); v.ServeRoutePrefix = "/hidden"; })));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("hidden").PutAsync("test", "disabled");
        var expires = app.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        foreach (var unsigned in new[] { $"/hidden/test?expires={expires}", $"/storage/hidden/test?expires={expires}" })
        {
            var resp = await app.GetAsync(HandSign(unsigned));
            Assert.NotEqual(200, resp.StatusCode);
            Assert.DoesNotContain("disabled", resp.Content);
        }
        Assert.ThrowsAny<Exception>(() => storage.Disk("hidden").TemporaryUrl("test", app.Clock.GetUtcNow().AddMinutes(5)));
    }

    // Finding 9: an already-expired URL cannot be generated, including expiry 0; access needs one valid expiry.
    [Fact]
    public async Task Finding09_ExpiredOrZeroExpiry_IsRefused_AndAccessNeedsOneValidExpiry()
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("nested/private", "local");
        Assert.Throws<ArgumentOutOfRangeException>(() => local.TemporaryUrl("nested/private", DateTimeOffset.UnixEpoch));
        Assert.Throws<ArgumentOutOfRangeException>(() => local.TemporaryUrl("nested/private", app.Clock.GetUtcNow().AddSeconds(-1)));

        foreach (var expires in new[] { "0", "", "1e20", "99999999999999999999", "-5", "12.5", "0x10" })
            (await app.GetAsync(HandSign($"/storage/nested/private?expires={expires}"))).AssertStatus(403);
        (await app.GetAsync(HandSign("/storage/nested/private"))).AssertStatus(403);
        var future = app.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds();
        (await app.GetAsync(HandSign($"/storage/nested/private?expires={future}&expires={future}"))).AssertStatus(403);
        // Correctly signed, but flagged as an upload: never served as a read.
        (await app.GetAsync(HandSign($"/storage/nested/private?expires={future}&upload=1"))).AssertStatus(403);
        (await app.GetAsync(HandSign($"/storage/nested/private?expires={future}"))).AssertOk();
    }

    // Finding 9: a valid signature still expires.
    [Fact]
    public async Task Finding09_ValidUrl_ExpiresAndCannotBeTampered()
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("private.txt", "classified");
        await local.PutAsync("other.txt", "other");
        var url = Relative(local.TemporaryUrl("private.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        (await app.GetAsync(url)).AssertOk();
        (await app.GetAsync(url.Replace("private.txt", "other.txt"))).AssertStatus(403);
        (await app.GetAsync(url.Replace("signature=", "signature=0"))).AssertStatus(403);
        (await app.GetAsync(url + "&upload=1")).AssertStatus(403);
        app.Travel(TimeSpan.FromMinutes(10));
        (await app.GetAsync(url)).AssertStatus(403);
    }

    // Findings 10 and 12: a single range only; multi-range and malformed headers get the full response.
    [Theory]
    [InlineData("bytes=0-", 206, "bytes 0-4/5", "local")]
    [InlineData("bytes=-3", 206, "bytes 2-4/5", "cal")]
    [InlineData("bytes=1-2", 206, "bytes 1-2/5", "oc")]
    [InlineData("bytes=1-99", 206, "bytes 1-4/5", "ocal")]
    [InlineData("bytes=-999999999999999999999999", 206, "bytes 0-4/5", "local")]
    [InlineData("bytes=-99", 206, "bytes 0-4/5", "local")]
    [InlineData("bytes=0-2,1-3", 200, null, "local")]
    [InlineData("bytes=0-1,345-", 200, null, "local")]
    [InlineData("bytes=-bogus", 200, null, "local")]
    [InlineData("bytes=3-2", 200, null, "local")]
    [InlineData("bytes=a-b", 200, null, "local")]
    [InlineData("items=0-1", 200, null, "local")]
    [InlineData("bytes=-0", 416, "bytes */5", "")]
    [InlineData("bytes=100-", 416, "bytes */5", "")]
    [InlineData("bytes=99999999999999999999999-", 416, "bytes */5", "")]
    public async Task Finding10_12_Ranges_FollowRfc9110_WithASingleRange(string range, int status, string? contentRange, string body)
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("r.txt", "local");
        var url = Relative(local.TemporaryUrl("r.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        var resp = await app.GetAsync(url, [new("Range", range)]);
        resp.AssertStatus(status);
        Assert.Equal(contentRange, resp.Header("Content-Range"));
        Assert.Equal(body, resp.Content);
    }

    [Fact]
    public async Task Finding10_ThousandsOfRanges_GetOneFullResponse()
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("r.txt", "local");
        var url = Relative(local.TemporaryUrl("r.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        var resp = await app.GetAsync(url, [new("Range", "bytes=" + string.Join(',', Enumerable.Repeat("0-0", 2000)))]);
        resp.AssertOk();
        Assert.Equal("local", resp.Content);
    }

    // Finding 12: HEAD ignores Range; 304 carries no Content-Length.
    [Fact]
    public async Task Finding12_HeadIgnoresRange_And304HasNoLength()
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("r.txt", "local");
        var url = Relative(local.TemporaryUrl("r.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        var head = await app.HeadAsync(url, [new("Range", "bytes=0-1")]);
        head.AssertOk();
        Assert.Equal("5", head.Header("Content-Length"));
        Assert.Null(head.Header("Content-Range"));

        var etag = (await app.GetAsync(url)).Header("ETag")!;
        var notModified = await app.GetAsync(url, [new("If-None-Match", etag)]);
        notModified.AssertStatus(304);
        Assert.Null(notModified.Header("Content-Length"));
        Assert.Empty(notModified.Content);
    }

    // Finding 11: local validators are weak, so an equal-length rewrite in the same second is never a strong match.
    [Fact]
    public async Task Finding11_EqualLengthRewriteInTheSameSecond_IsNotServedAsTheOldVersion()
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("nested/private", "local");
        var url = Relative(local.TemporaryUrl("nested/private", app.Clock.GetUtcNow().AddMinutes(5)));
        var first = await app.GetAsync(url);
        var etag = first.Header("ETag")!;
        Assert.StartsWith("W/\"", etag);
        var lastModified = DateTimeOffset.Parse(first.Header("Last-Modified")!, CultureInfo.InvariantCulture);

        await local.PutAsync("nested/private", "other");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "root", "nested", "private"), lastModified.UtcDateTime);

        var conditional = await app.GetAsync(url, [new("If-None-Match", etag)]);
        conditional.AssertOk();
        Assert.Equal("other", conditional.Content);
        var ifRange = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", etag)]);
        ifRange.AssertOk();
        Assert.Equal("other", ifRange.Content);
    }

    // Finding 11 and the surviving date mutant: If-Range with a date matches only the exact, settled Last-Modified.
    [Fact]
    public async Task Finding11_IfRangeDate_MatchesOnlyTheExactLastModified()
    {
        await using var app = TestApplication.Create(Builder());
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("r.txt", "local");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "root", "r.txt"), DateTime.UtcNow.AddMinutes(-10));
        var url = Relative(local.TemporaryUrl("r.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        var lastModified = DateTimeOffset.Parse((await app.GetAsync(url)).Header("Last-Modified")!, CultureInfo.InvariantCulture);

        var exact = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", lastModified.ToString("R", CultureInfo.InvariantCulture))]);
        exact.AssertStatus(206);
        Assert.Equal("loc", exact.Content);
        var earlier = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", lastModified.AddSeconds(-1).ToString("R", CultureInfo.InvariantCulture))]);
        earlier.AssertOk();
        Assert.Equal("local", earlier.Content);
        var later = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", lastModified.AddSeconds(1).ToString("R", CultureInfo.InvariantCulture))]);
        later.AssertOk();
        var weak = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", (await app.GetAsync(url)).Header("ETag")!)]);
        weak.AssertOk();

        // A Last-Modified that is not at least a second in the past is not a strong validator: the full body.
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "root", "r.txt"), DateTime.UtcNow.AddHours(1));
        var unsettledModified = (await app.GetAsync(url)).Header("Last-Modified")!;
        var unsettled = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", unsettledModified)]);
        unsettled.AssertOk();
        Assert.Equal("local", unsettled.Content);
    }

    // Finding 11: conditionals are evaluated against the validators actually sent.
    [Fact]
    public async Task Finding11_CallerValidators_AreTheOnesCompared()
    {
        await using var app = TestApplication.Create(Application.Configure()
            .WithServices(s => s.AddStorage(o => o.AddLocal("local", v => v.Root = Path.Combine(_dir, "root"))))
            .WithRoutes(r => r.Map(router => router.Get("/custom", (svc, _) =>
                new ValueTask<LaraNet.Core.Http.Response>(svc.GetRequiredService<IStorageManager>().ResponseAsync("c.txt",
                    headers: new Dictionary<string, string> { ["ETag"] = "\"custom-v1\"" }))))));
        await app.Services.GetRequiredService<IStorageManager>().PutAsync("c.txt", "custom");
        var first = await app.GetAsync("/custom");
        Assert.Equal("\"custom-v1\"", first.Header("ETag"));
        (await app.GetAsync("/custom", [new("If-None-Match", "\"custom-v1\"")])).AssertStatus(304);
        var ranged = await app.GetAsync("/custom", [new("Range", "bytes=0-1"), new("If-Range", "\"custom-v1\"")]);
        ranged.AssertStatus(206);
        Assert.Equal("cu", ranged.Content);
    }

    internal static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal static async Task WaitForPortAsync(int port)
    {
        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (System.Net.Sockets.SocketException)
            {
                await Task.Delay(50);
            }
        }
        throw new TimeoutException($"Nothing listened on port {port}.");
    }
}
