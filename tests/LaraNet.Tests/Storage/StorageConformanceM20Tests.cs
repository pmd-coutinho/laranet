using System.Text;
using System.Text.Json;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Diffs LaraNet.Storage against Laravel 12.77.0's recorded output in <c>conformance/m20-laravel/recorded/laravel.json</c>.
/// </summary>
public sealed class StorageConformanceM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-conf-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    private static JsonDocument LoadRecording()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LaraNet.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir.FullName, "conformance", "m20-laravel", "recorded", "laravel.json");
        Assert.True(File.Exists(path), $"Recording not found at {path}");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    [Fact]
    public void HashNames_MatchLaravelFormatAndExtensions()
    {
        using var doc = LoadRecording();
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

        foreach (var item in doc.RootElement.GetProperty("hashNames").EnumerateArray())
        {
            var inputName = item.GetProperty("inputName").GetString()!;
            var path = item.GetProperty("path").ValueKind == JsonValueKind.Null ? null : item.GetProperty("path").GetString();
            var expectedStemLen = item.GetProperty("stemLength").GetInt32();
            var expectedExt = item.GetProperty("extension").GetString()!;
            var expectedPrefix = item.GetProperty("prefix").GetString()!;

            byte[] content = inputName switch
            {
                "avatar.png" => pngBytes,
                "notes.txt" => Encoding.UTF8.GetBytes("hello world\n"),
                "data.json" => Encoding.UTF8.GetBytes("{\"a\":1}"),
                _ => [0x00, 0x01, 0x02, 0x03],
            };

            var file = UploadedFileFake.CreateWithContent(inputName, content);
            var actual = file.HashName(path);

            Assert.StartsWith(expectedPrefix, actual);
            var baseName = Path.GetFileName(actual);
            var dot = baseName.LastIndexOf('.');
            var stem = dot < 0 ? baseName : baseName[..dot];
            var ext = dot < 0 ? string.Empty : baseName[(dot + 1)..];

            Assert.Equal(expectedStemLen, stem.Length);
            Assert.All(stem, c => Assert.True(char.IsAsciiLetterOrDigit(c)));
            Assert.Equal(expectedExt, ext);
        }
    }

    [Fact]
    public void ContentDispositions_MatchLaravelByteForByte()
    {
        using var doc = LoadRecording();
        foreach (var item in doc.RootElement.GetProperty("contentDispositions").EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            var expectedInline = item.GetProperty("inline").GetString()!;
            var expectedAttachment = item.GetProperty("attachment").GetString()!;

            Assert.Equal(expectedInline, ContentDispositionFormatter.Format("inline", name));
            Assert.Equal(expectedAttachment, ContentDispositionFormatter.Format("attachment", name));
        }
    }

    [Fact]
    public async Task MimeTypes_MatchLaravelRecording()
    {
        using var doc = LoadRecording();
        var disk = new LocalDisk("local", new LocalDiskOptions { Root = _root });
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

        var contents = new Dictionary<string, byte[]>
        {
            ["mime/hello.txt"] = Encoding.UTF8.GetBytes("Hello, world!\n"),
            ["mime/data.json"] = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}"),
            ["mime/pixel.png"] = pngBytes,
            ["mime/doc.pdf"] = Encoding.UTF8.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n"),
            ["mime/page.html"] = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>hi</body></html>"),
            ["mime/vector.svg"] = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"),
            ["mime/styles.css"] = Encoding.UTF8.GetBytes("body { color: red; }\n"),
            ["mime/app.js"] = Encoding.UTF8.GetBytes("console.log('hi');\n"),
            ["mime/table.csv"] = Encoding.UTF8.GetBytes("a,b,c\n1,2,3\n"),
            ["mime/raw.bin"] = [0x00, 0x01, 0x02, 0x03, 0xFF, 0xFE],
        };

        foreach (var item in doc.RootElement.GetProperty("mimeTypes").EnumerateArray())
        {
            var path = item.GetProperty("path").GetString()!;
            var expectedMime = item.GetProperty("mimeType").GetString()!;
            await disk.PutAsync(path, contents[path]);
            Assert.Equal(expectedMime, await disk.MimeTypeAsync(path));
        }
    }

    [Fact]
    public async Task PublicUrls_TemporaryUrls_Checksums_And_PrependAppend_MatchLaravelByteForByte()
    {
        using var doc = LoadRecording();
        var appKey = doc.RootElement.GetProperty("appKey").GetString()!;
        var appUrl = doc.RootElement.GetProperty("appUrl").GetString()!;

        var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddSingleton(new AppKey(appKey, []));
                s.AddSignedUrls(appUrl);
                s.AddStorage(st =>
                {
                    // The recorded expiry (2027-01-15) is beyond the default 7-day lifetime cap.
                    st.AddLocal("local", o => { o.Root = _root; o.Serve = true; o.MaxTemporaryUrlLifetime = TimeSpan.FromDays(3650); });
                    st.AddPublic("public", o => { o.Root = _root; o.Url = appUrl + "/storage"; });
                });
            })
            .Build();

        await using (app)
        {
            var storage = app.Services.GetRequiredService<IStorageManager>();
            var pub = storage.Disk("public");
            var local = storage.Disk("local");

            foreach (var item in doc.RootElement.GetProperty("publicUrls").EnumerateArray())
            {
                var path = item.GetProperty("path").GetString()!;
                var expectedUrl = item.GetProperty("url").GetString()!;
                Assert.Equal(expectedUrl, pub.Url(path));
            }

            foreach (var item in doc.RootElement.GetProperty("temporaryUrls").EnumerateArray())
            {
                var path = item.GetProperty("path").GetString()!;
                var expires = DateTimeOffset.FromUnixTimeSeconds(item.GetProperty("expires").GetInt64());
                var expectedUrl = item.GetProperty("url").GetString()!;
                // LaraNet signs the host-independent relative path and query (matching Laravel's
                // temporarySignedRoute(..., absolute: false)), with the same path encoding and expires query, so the
                // whole URL, signature included, is byte-identical to Laravel's recording.
                var actualString = local.TemporaryUrl(path, expires);
                Assert.Equal(expectedUrl, actualString);
                var laravel = new Uri(expectedUrl);
                var actual = new Uri(actualString);
                Assert.Equal(laravel.GetLeftPart(UriPartial.Path), actual.GetLeftPart(UriPartial.Path));
                var query = actual.Query.TrimStart('?');
                var signatureAt = query.IndexOf("&signature=", StringComparison.Ordinal);
                var unsigned = query[..signatureAt];
                Assert.Equal($"expires={expires.ToUnixTimeSeconds()}", unsigned);
                var canonical = "/" + actual.AbsolutePath.Trim('/') + "?" + unsigned;
                var expectedSignature = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(appKey), System.Text.Encoding.UTF8.GetBytes(canonical)));
                Assert.Equal(expectedSignature, query[(signatureAt + "&signature=".Length)..]);
            }

            // Checksums
            var cs = doc.RootElement.GetProperty("checksums");
            await local.PutAsync("check.txt", cs.GetProperty("content").GetString()!);
            Assert.Equal(cs.GetProperty("md5").GetString(), await local.ChecksumAsync("check.txt", "md5"));
            Assert.Equal(cs.GetProperty("sha1").GetString(), await local.ChecksumAsync("check.txt", "sha1"));
            Assert.Equal(cs.GetProperty("sha256").GetString(), await local.ChecksumAsync("check.txt", "sha256"));

            // Prepend / Append
            await local.PutAsync("lines.txt", "middle");
            await local.PrependAsync("lines.txt", "first");
            await local.AppendAsync("lines.txt", "last");
            Assert.Equal(doc.RootElement.GetProperty("prependAppend").GetString(), await local.GetStringAsync("lines.txt"));
        }
    }
}
