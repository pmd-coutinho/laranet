using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed class StorageSecurityM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-sec-root-");
    private readonly string _outside = StorageTestSupport.CreateTempDir("m20-sec-outside-");

    public void Dispose()
    {
        StorageTestSupport.SafeDeleteDir(_root);
        StorageTestSupport.SafeDeleteDir(_outside);
    }

    private LocalDisk CreateDisk() => new("local", new LocalDiskOptions { Root = _root, Throw = true });

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    [InlineData(@"..\outside.txt")]
    [InlineData(@"a\..\..\outside.txt")]
    [InlineData("file\0.txt")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"\\server\share\secret.txt")]
    [InlineData("\uFF0E\uFF0E/outside.txt")] // fullwidth dot-dot NFKC traversal
    public async Task PathTraversal_NulBytes_WindowsRoots_And_UnicodeTricks_AreRejected(string malicious)
    {
        var disk = CreateDisk();
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.PutAsync(malicious, "bad"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync(malicious));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.DeleteAsync(malicious));
    }

    [Fact]
    public async Task LeadingSlash_StaysContainedInsideDiskRoot()
    {
        var disk = CreateDisk();
        await disk.PutAsync("/etc/passwd", "not-system-passwd");

        var resolved = disk.Path("/etc/passwd");
        Assert.StartsWith(Path.GetFullPath(_root), resolved, StringComparison.Ordinal);
        Assert.Equal("not-system-passwd", await disk.GetStringAsync("etc/passwd"));
    }

    [Fact]
    public async Task UnicodeNormalization_NfcAndNfd_ResolveConsistentlyInsideRoot()
    {
        var disk = CreateDisk();
        var nfc = "caf\u00E9.txt";          // composed é
        var nfd = "cafe\u0301.txt";         // decomposed e + combining acute

        // Keys are byte-literal, as Flysystem's: LaraNet no longer NFC-normalizes (which also differed between ICU and
        // invariant-globalization builds, review finding 33). Composed and decomposed names are different keys on
        // Linux; normalization-insensitive filesystems (APFS) may still treat them as one (docs/parity/storage.md).
        await disk.PutAsync(nfc, "espresso");
        Assert.Equal("espresso", await disk.GetStringAsync(nfc));
        if (OperatingSystem.IsLinux())
        {
            Assert.False(await disk.FileExistsAsync(nfd));
            await disk.PutAsync(nfd, "ristretto");
            Assert.Equal("espresso", await disk.GetStringAsync(nfc));
            Assert.Equal("ristretto", await disk.GetStringAsync(nfd));
        }
        Assert.All(await disk.AllFilesAsync(), f => Assert.False(f.Contains("..", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task SymlinksPointingOutsideRoot_AreBlockedOnReadWriteDeleteAndExcludedFromListings()
    {
        var outsideFile = Path.Combine(_outside, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "TOP_SECRET");

        // 1. Direct file symlink pointing outside root
        var fileLink = Path.Combine(_root, "escape-file.txt");
        File.CreateSymbolicLink(fileLink, outsideFile);

        // 2. Intermediate directory symlink pointing outside root
        var dirLink = Path.Combine(_root, "escape-dir");
        Directory.CreateSymbolicLink(dirLink, _outside);

        var disk = CreateDisk();

        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync("escape-file.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.PutAsync("escape-file.txt", "overwrite"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.DeleteAsync("escape-file.txt"));

        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync("escape-dir/secret.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.PutAsync("escape-dir/new.txt", "pwn"));

        // Outside file was never touched
        Assert.Equal("TOP_SECRET", await File.ReadAllTextAsync(outsideFile));

        // Listings exclude escaping symlinks
        var allFiles = await disk.AllFilesAsync();
        Assert.DoesNotContain("escape-file.txt", allFiles);
        Assert.DoesNotContain("escape-dir/secret.txt", allFiles);
    }

    [Fact]
    public async Task SignedTemporaryUrls_CannotBeForged_Tampered_OrReusedPastExpiry()
    {
        var builder = Application.Configure()
            .WithServices(s =>
            {
                s.AddWeb();
                s.AddSingleton(new AppKey("base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", []));
                s.AddSignedUrls("http://localhost");
                s.AddStorage(st => st.AddLocal("local", o => { o.Root = _root; o.Serve = true; }));
            });

        await using var app = TestApplication.Create(builder);
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.PutAsync("private.txt", "classified");
        await storage.PutAsync("other.txt", "other-classified");

        var validUrl = storage.TemporaryUrl("private.txt", app.Clock.GetUtcNow().AddMinutes(5));
        var uri = new Uri(validUrl);

        // Valid before expiry -> 200
        (await app.GetAsync(uri.PathAndQuery)).AssertOk();

        // Forged signature -> 403
        var forged = uri.PathAndQuery.Replace("signature=", "signature=deadbeef");
        (await app.GetAsync(forged)).AssertStatus(403);

        // Missing signature -> not served: unsigned requests fall through to static files and end as 404, so the
        // public disk's link can share the /storage prefix (documented difference: Laravel answers 403).
        (await app.GetAsync("/storage/private.txt")).AssertStatus(404);

        // Tampered path with original signature -> 403
        var tamperedPath = "/storage/other.txt" + uri.Query;
        (await app.GetAsync(tamperedPath)).AssertStatus(403);

        // Encoded traversal on serve route -> 403
        (await app.GetAsync("/storage/%2e%2e%2fsecret.txt" + uri.Query)).AssertStatus(403);

        // Time travel past expiry -> 403
        app.Travel(TimeSpan.FromMinutes(10));
        (await app.GetAsync(uri.PathAndQuery)).AssertStatus(403);
    }

    [Fact]
    public void ContentDisposition_PreventsHeaderInjectionAndPathLeaks()
    {
        var header = ContentDispositionFormatter.Format("attachment", "../../evil\r\nX-Injected: pwned\0.pdf");
        Assert.DoesNotContain("\r", header, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", header, StringComparison.Ordinal);
        Assert.DoesNotContain('\0', header);
        Assert.DoesNotContain("..", header, StringComparison.Ordinal);
        Assert.StartsWith("attachment; filename=", header);
    }
}
