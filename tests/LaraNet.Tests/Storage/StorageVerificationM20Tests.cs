using System.Globalization;
using System.Runtime.InteropServices;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.IO;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Regression tests for the issues the M20 fix verification found (N1–N14). Each major ports the verifier's probe.
/// </summary>
public sealed class StorageVerificationM20Tests : IDisposable
{
    private readonly string _dir = StorageTestSupport.CreateTempDir("m20-verify-fix-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_dir);

    private static string Relative(string url) => new Uri(url).PathAndQuery;

    private static ApplicationBuilder Signed(Action<StorageOptions> disks)
        => Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddSingleton(new AppKey(StorageServingM20Tests.Key, []));
            s.AddSignedUrls("http://localhost");
            s.AddStorage(disks);
        });

    // ------------------------------------------------------------------------------------------------ N1

    // N1 (the verifier's ChangedMount probe): the mount stays bound to its configured directory; a re-pointed link is
    // refused, never followed.
    [Fact]
    public async Task N1_StaticMount_StaysBoundToItsConfiguredDirectory()
    {
        var pub = Directory.CreateDirectory(Path.Combine(_dir, "public")).FullName;
        var disk = Directory.CreateDirectory(Path.Combine(_dir, "disk")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        var link = Path.Combine(pub, "storage");
        File.WriteAllText(Path.Combine(disk, "marker.txt"), "configured");
        File.WriteAllText(Path.Combine(other, "marker.txt"), "alternate");
        Directory.CreateSymbolicLink(link, disk);
        await using var app = TestApplication.Create(Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddStaticFiles(pub);
            s.AddStorage(o => { o.AddPublic("public", v => v.Root = disk); o.Links[link] = disk; });
        }));

        Assert.Equal("configured", (await app.GetAsync("/storage/marker.txt")).Content);

        // Re-pointed at another directory: refused.
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, other);
        var repointed = await app.GetAsync("/storage/marker.txt");
        Assert.Equal(404, repointed.StatusCode);
        Assert.NotEqual("alternate", repointed.Content);

        // Removed: refused.
        Directory.Delete(link);
        Assert.Equal(404, (await app.GetAsync("/storage/marker.txt")).StatusCode);

        // Pointing at the configured directory again (storage:link --force): served again.
        Directory.CreateSymbolicLink(link, disk);
        Assert.Equal("configured", (await app.GetAsync("/storage/marker.txt")).Content);
    }

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    // N1: while the link flips between the configured directory and another one, every request is served from the
    // configured directory or refused; the link is never followed at the moment of the read.
    [Fact]
    public async Task N1_LinkFlippingDuringRequests_NeverServesTheOtherDirectory()
    {
        if (!SecureRoot.IsNative)
            return;
        var pub = Directory.CreateDirectory(Path.Combine(_dir, "public")).FullName;
        var disk = Directory.CreateDirectory(Path.Combine(_dir, "disk")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        var link = Path.Combine(pub, "storage");
        File.WriteAllText(Path.Combine(disk, "marker.txt"), "configured");
        File.WriteAllText(Path.Combine(other, "marker.txt"), "alternate");
        Directory.CreateSymbolicLink(link, disk);
        await using var app = TestApplication.Create(Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddStaticFiles(pub);
            s.AddStorage(o => { o.AddPublic("public", v => v.Root = disk); o.Links[link] = disk; });
        }));
        Assert.Equal("configured", (await app.GetAsync("/storage/marker.txt")).Content);

        int served = 0, refused = 0, leaked = 0, flips = 0;
        using var stop = new CancellationTokenSource();
        var flipper = new Thread(() =>
        {
            var spare = link + ".next";
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                File.Delete(spare);
                Directory.CreateSymbolicLink(spare, i % 2 == 0 ? other : disk);
                Rename(spare, link);
                Interlocked.Increment(ref flips);
            }
        });
        flipper.Start();
        try
        {
            for (var i = 0; i < 3000; i++)
            {
                var response = await app.GetAsync("/storage/marker.txt");
                if (response.StatusCode == 404)
                    refused++;
                else if (response.Content == "configured")
                    served++;
                else
                    leaked++;
            }
        }
        finally
        {
            stop.Cancel();
            flipper.Join();
        }
        Assert.True(leaked == 0, $"served {served}, refused {refused}, other directory {leaked}, flips {flips}");
        Assert.True(flips > 10, $"the link flipped only {flips} times");
    }

    // N1: a link that was already stale when the application started is never followed either.
    [Fact]
    public async Task N1_StaleLinkAtStartup_IsRefused()
    {
        var pub = Directory.CreateDirectory(Path.Combine(_dir, "public")).FullName;
        var disk = Directory.CreateDirectory(Path.Combine(_dir, "disk")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        var link = Path.Combine(pub, "storage");
        File.WriteAllText(Path.Combine(disk, "marker.txt"), "configured");
        File.WriteAllText(Path.Combine(other, "marker.txt"), "alternate");
        Directory.CreateSymbolicLink(link, other);
        await using var app = TestApplication.Create(Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddStaticFiles(pub);
            s.AddStorage(o => { o.AddPublic("public", v => v.Root = disk); o.Links[link] = disk; });
        }));

        Assert.Equal(404, (await app.GetAsync("/storage/marker.txt")).StatusCode);
    }

    // N1: storage:link reports an existing link that points elsewhere, and --force repoints it.
    [Fact]
    public void N1_StorageLink_ReportsAndRepairsAMismatchedLink()
    {
        var pub = Directory.CreateDirectory(Path.Combine(_dir, "public")).FullName;
        var disk = Directory.CreateDirectory(Path.Combine(_dir, "disk")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        var link = Path.Combine(pub, "storage");
        Directory.CreateSymbolicLink(link, other);
        var options = new StorageOptions();
        options.Links[link] = disk;

        var kept = Assert.Single(StorageLinkCommand.Run(options));
        Assert.True(kept.TargetMismatch);
        Assert.False(kept.Created);
        Assert.Contains("--force", kept.Message, StringComparison.Ordinal);
        Assert.Equal(other, new FileInfo(link).LinkTarget);

        var repaired = Assert.Single(StorageLinkCommand.Run(options, force: true));
        Assert.True(repaired.Replaced);
        Assert.Equal(disk, new FileInfo(link).LinkTarget);
        Assert.False(Assert.Single(StorageLinkCommand.Run(options)).TargetMismatch);
    }

    // N1 (recheck R2): storage:link compares identities, so a target reached through an aliasing link in its
    // ancestors (macOS /var -> /private/var) is not a mismatch.
    [Fact]
    public void N1_StorageLink_ComparesIdentities_NotPaths()
    {
        var pub = Directory.CreateDirectory(Path.Combine(_dir, "public")).FullName;
        var real = Directory.CreateDirectory(Path.Combine(_dir, "private-var")).FullName;
        var alias = Path.Combine(_dir, "var");
        Directory.CreateSymbolicLink(alias, real);
        Directory.CreateDirectory(Path.Combine(real, "app", "public"));
        var link = Path.Combine(pub, "storage");

        // The link was made through the real path; the configuration names the alias.
        Directory.CreateSymbolicLink(link, Path.Combine(real, "app", "public"));
        var options = new StorageOptions();
        options.Links[link] = Path.Combine(alias, "app", "public");
        var kept = Assert.Single(StorageLinkCommand.Run(options));
        Assert.False(kept.TargetMismatch, kept.Message);
        Assert.False(kept.Created);

        // A relative link to the same directory agrees too; a dangling link does not.
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, Path.Combine("..", "private-var", "app", "public"));
        Assert.False(Assert.Single(StorageLinkCommand.Run(options)).TargetMismatch);
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, Path.Combine(_dir, "missing"));
        Assert.True(Assert.Single(StorageLinkCommand.Run(options)).TargetMismatch);
    }

    // N1 (recheck R2): a directory or file standing where the link should be is reported, with or without --force,
    // and never replaced.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void N1_StorageLink_ReportsADirectoryOrFileInPlaceOfTheLink(bool directory, bool force)
    {
        var pub = Directory.CreateDirectory(Path.Combine(_dir, "public")).FullName;
        var disk = Directory.CreateDirectory(Path.Combine(_dir, "disk")).FullName;
        var link = Path.Combine(pub, "storage");
        if (directory)
            Directory.CreateDirectory(link);
        else
            File.WriteAllText(link, "x");
        var options = new StorageOptions();
        options.Links[link] = disk;

        var result = Assert.Single(StorageLinkCommand.Run(options, force: force));
        Assert.True(result.TargetMismatch);
        Assert.True(result.NotALink);
        Assert.False(result.Created);
        Assert.False(result.Replaced);
        Assert.Contains("not a symbolic link", result.Message, StringComparison.Ordinal);
        Assert.Null(new FileInfo(link).LinkTarget);
    }

    // ------------------------------------------------------------------------------------------------ N2

    public static TheoryData<string> PrefixCases => new()
    {
        "prefix+url", "prefix", "prefix+serveRoutePrefix", "scope", "nested-scope", "scope-over-prefix",
    };

    // N2 (the verifier's P1 and P1b): a signed URL serves exactly the key it was signed for, with the prefix applied
    // once, for every combination of Prefix, Url, ServeRoutePrefix, scoped disks and nested scopes.
    [Theory]
    [MemberData(nameof(PrefixCases))]
    public async Task N2_SignedUrls_ApplyEachPrefixExactlyOnce(string shape)
    {
        var root = Path.Combine(_dir, "media");
        await using var app = TestApplication.Create(Signed(o =>
        {
            switch (shape)
            {
                case "prefix+url":
                    o.AddLocal("media", v => { v.Root = root; v.Serve = true; v.Url = "/media"; v.Prefix = "t1"; });
                    break;
                case "prefix":
                    o.AddLocal("media", v => { v.Root = root; v.Serve = true; v.Prefix = "t1"; });
                    break;
                case "prefix+serveRoutePrefix":
                    o.AddLocal("media", v => { v.Root = root; v.Serve = true; v.ServeRoutePrefix = "/media"; v.Prefix = "t1"; });
                    break;
                case "scope":
                    o.AddLocal("media", v => { v.Root = root; v.Serve = true; v.Url = "/media"; });
                    o.AddScoped("t1", "media", "t1");
                    break;
                case "nested-scope":
                    o.AddLocal("media", v => { v.Root = root; v.Serve = true; v.Url = "/media"; });
                    o.AddScoped("outer", "media", "t0");
                    o.AddScoped("t1", "outer", "t1");
                    break;
                case "scope-over-prefix":
                    o.AddLocal("media", v => { v.Root = root; v.Serve = true; v.Url = "/media"; v.Prefix = "t0"; });
                    o.AddScoped("t1", "media", "t1");
                    break;
            }
        }));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var disk = shape.StartsWith("prefix", StringComparison.Ordinal) ? storage.Disk("media") : storage.Disk("t1");
        var expectedDir = shape switch
        {
            "nested-scope" or "scope-over-prefix" => Path.Combine(root, "t0", "t1"),
            _ => Path.Combine(root, "t1"),
        };

        Assert.True(await disk.PutAsync("k.txt", "right"));
        Assert.Equal("right", File.ReadAllText(Path.Combine(expectedDir, "k.txt")));
        // A decoy where a doubled prefix would land.
        Directory.CreateDirectory(Path.Combine(expectedDir, "t1"));
        File.WriteAllText(Path.Combine(expectedDir, "t1", "k.txt"), "wrong-key");

        var url = Relative(disk.TemporaryUrl("k.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        var response = await app.GetAsync(url);
        response.AssertOk();
        Assert.Equal("right", response.Content);
        var head = await app.HeadAsync(url);
        head.AssertOk();
        Assert.Equal("5", head.Header("Content-Length"));
    }

    // ------------------------------------------------------------------------------------------------ N3

    // N3 (the verifier's P9): keys beyond the length bounds fail cleanly; existence checks answer false.
    [Fact]
    public async Task N3_OverlongKeys_FailCleanly_AndExistenceChecksAnswerFalse()
    {
        var root = Path.Combine(_dir, "deep");
        using var silent = new LocalDisk("deep", new LocalDiskOptions { Root = root });
        using var loud = new LocalDisk("deep", new LocalDiskOptions { Root = root, Throw = true });
        Assert.True(await silent.PutAsync("ok.txt", "fine"));
        var deep = string.Join('/', Enumerable.Repeat("a", 3000)) + "/f";
        var wide = new string('w', 256);

        foreach (var key in new[] { deep, wide, "dir/" + wide + "/f" })
        {
            Assert.False(await silent.PutAsync(key, "x"));
            await Assert.ThrowsAsync<StorageKeyTooLongException>(() => loud.PutAsync(key, "x"));
            Assert.False(await silent.ExistsAsync(key));
            Assert.False(await loud.ExistsAsync(key));
            Assert.True(await loud.MissingAsync(key));
            Assert.False(await loud.FileExistsAsync(key));
            Assert.False(await loud.DirectoryExistsAsync(key));
            Assert.Null(await silent.GetAsync(key));
            Assert.False(await silent.AppendAsync(key, "x"));
            Assert.Equal(404, (await silent.ResponseAsync(key)).StatusCode);
        }
        Assert.Equal(["ok.txt"], await loud.AllFilesAsync());

        // At the bounds: four 255-byte segments, 1023 bytes in all.
        var longest = string.Join('/', Enumerable.Repeat(new string('b', 255), 4));
        Assert.True(await loud.PutAsync(longest, "edge"));
        Assert.Equal("edge", await loud.GetStringAsync(longest));
        Assert.Throws<StorageKeyTooLongException>(() => PathNormalizer.Normalize(longest + "/cc"));
    }

    // N3: a tree deeper than any key, made outside the disk, does not break listings (openat2 and the walk).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task N3_TreeDeeperThanAnyKey_IsSkippedByListings(bool walk)
    {
        const int depth = 600;
        var root = Path.Combine(_dir, "deep-" + walk);
        await CreateDeepChainAsync(root, "a", depth, "f", "deep");
        try
        {
            using var disk = new LocalDisk("deep", new LocalDiskOptions { Root = root, Throw = true });
            await disk.PutAsync("ok.txt", "fine");

            var previous = SecureRoot.DisableOpenat2;
            SecureRoot.DisableOpenat2 = walk;
            try
            {
                var files = await disk.AllFilesAsync();
                Assert.Equal(["ok.txt"], files);
                var directories = await disk.AllDirectoriesAsync();
                Assert.All(directories, d => Assert.True(System.Text.Encoding.UTF8.GetByteCount(d) <= PathNormalizer.MaxKeyBytes));
                Assert.Contains("a", directories);
            }
            finally
            {
                SecureRoot.DisableOpenat2 = previous;
            }
        }
        finally
        {
            DeleteDeepChain(root, "a", depth);
        }
    }

    private static async Task CreateDeepChainAsync(string root, string segment, int depth, string leafFile, string content)
    {
        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var current = SecureRoot.Open(root, create: true, createMode: dirMode);
        try
        {
            for (var i = 0; i < depth; i++)
            {
                var next = current.OpenDirectory(segment, create: true, mode: dirMode);
                current.Dispose();
                current = next;
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            await current.WriteAtomicAsync(leafFile, (s, ct) => s.WriteAsync(bytes, ct).AsTask(), fileMode, dirMode, CancellationToken.None);
        }
        finally
        {
            current.Dispose();
        }
    }

    private static void DeleteDeepChain(string root, string segment, int depth)
    {
        // Peel off the bottom of the chain in chunks so neither PATH_MAX (1,024 on macOS) nor open-fd limits are exceeded.
        const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const int chunk = 50;
        for (var remaining = depth; remaining > 0; remaining = Math.Max(0, remaining - chunk))
        {
            var targetDepth = Math.Max(0, remaining - chunk);
            var current = SecureRoot.Open(root);
            try
            {
                for (var i = 0; i < targetDepth; i++)
                {
                    var next = current.OpenDirectory(segment, create: false, mode: dirMode);
                    current.Dispose();
                    current = next;
                }
                current.DeleteDirectory(segment);
            }
            finally
            {
                current.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------------------------------------ N5

    // N5 (the verifier's P6): a response that is never written holds no descriptor.
    [Fact]
    public async Task N5_UnwrittenResponses_HoldNoFileOpen()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var root = Path.Combine(_dir, "leak");
        using var disk = new LocalDisk("leak", new LocalDiskOptions { Root = root });
        await disk.PutAsync("f", "x");
        static int Count(string root) => Directory.GetFiles("/proc/self/fd").Count(p =>
        {
            try
            {
                return new FileInfo(p).LinkTarget?.StartsWith(root + "/", StringComparison.Ordinal) == true;
            }
            catch (IOException)
            {
                return false;
            }
        });
        var before = Count(root);
        var responses = new List<LaraNet.Core.Http.Response>();
        for (var i = 0; i < 50; i++)
            responses.Add(await disk.ResponseAsync("f"));
        Assert.Equal(before, Count(root));
        GC.KeepAlive(responses);
    }

    // N5: a file replaced between preparing and writing the response fails the response; it never sends the new file
    // under the old headers.
    [Fact]
    public async Task N5_FileReplacedBeforeTheResponseIsWritten_FailsInsteadOfSendingOtherBytes()
    {
        var root = Path.Combine(_dir, "swap");
        using var disk = new LocalDisk("swap", new LocalDiskOptions { Root = root });
        await disk.PutAsync("f.txt", "first");
        var pending = await disk.ResponseAsync("f.txt");
        await disk.PutAsync("f.txt", "second, longer");

        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Assert.ThrowsAnyAsync<StorageException>(() => pending.WriteToAsync(context.Response, default));
        Assert.Empty(((MemoryStream)context.Response.Body).ToArray());
    }

    // N5: a file replaced by one of the same length and modification time is still another file (another inode).
    [Fact]
    public async Task N5_SameSizeSameTimeReplacement_IsStillRefused()
    {
        var root = Path.Combine(_dir, "same");
        using var disk = new LocalDisk("same", new LocalDiskOptions { Root = root });
        var path = Path.Combine(root, "f.txt");
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await disk.PutAsync("f.txt", "first");
        File.SetLastWriteTimeUtc(path, stamp);
        var pending = await disk.ResponseAsync("f.txt");
        await disk.PutAsync("f.txt", "fir5t");
        File.SetLastWriteTimeUtc(path, stamp);

        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Assert.ThrowsAnyAsync<StorageException>(() => pending.WriteToAsync(context.Response, default));
        Assert.Empty(((MemoryStream)context.Response.Body).ToArray());
    }

    // N5: a file changed in place (same inode) whose modification time was put back is caught by its length.
    [Fact]
    public async Task N5_InPlaceChangeWithTheSameTime_IsStillRefused()
    {
        var root = Path.Combine(_dir, "inplace");
        using var disk = new LocalDisk("inplace", new LocalDiskOptions { Root = root });
        var path = Path.Combine(root, "f.txt");
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        await disk.PutAsync("f.txt", "first");
        File.SetLastWriteTimeUtc(path, stamp);
        var pending = await disk.ResponseAsync("f.txt");
        File.AppendAllText(path, " and more");
        File.SetLastWriteTimeUtc(path, stamp);

        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Assert.ThrowsAnyAsync<StorageException>(() => pending.WriteToAsync(context.Response, default));
    }

    // ------------------------------------------------------------------------------------------------ N6

    // N6: the native bindings describe LP64 only; a 32-bit process uses the path-based fallback.
    [Fact]
    public void N6_NativeBindings_AreUsedOnlyInA64BitProcess()
    {
        if (!Environment.Is64BitProcess)
        {
            Assert.False(SecureRoot.IsNative);
            return;
        }
        if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
            Assert.True(SecureRoot.IsNative);
    }

    // ------------------------------------------------------------------------------------------------ N7

    // N7 (the verifier's P10): put, append and prepend keep an existing file's visibility unless one is given.
    [Fact]
    public async Task N7_Rewrites_KeepTheExistingVisibility_UnlessOneIsGiven()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(_dir, "vis");
        using var disk = new LocalDisk("vis", new LocalDiskOptions { Root = root, Throw = true });
        await disk.PutAsync("p.txt", "a", new StorageWriteOptions { Visibility = StorageVisibility.Public });
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("p.txt"));

        await disk.AppendAsync("p.txt", "b");
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("p.txt"));
        await disk.PrependAsync("p.txt", "c");
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("p.txt"));
        await disk.PutAsync("p.txt", "overwrite");
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("p.txt"));
        Assert.Equal("overwrite", await disk.GetStringAsync("p.txt"));

        await disk.PutAsync("p.txt", "private now", new StorageWriteOptions { Visibility = StorageVisibility.Private });
        Assert.Equal(StorageVisibility.Private, await disk.GetVisibilityAsync("p.txt"));
        await disk.AppendAsync("p.txt", "still");
        Assert.Equal(StorageVisibility.Private, await disk.GetVisibilityAsync("p.txt"));

        // A new file gets the disk's default.
        await disk.PutAsync("new.txt", "n");
        Assert.Equal(StorageVisibility.Private, await disk.GetVisibilityAsync("new.txt"));

        // A disk whose visibility is configured applies it on every write, as Flysystem's config does.
        using var configured = new LocalDisk("vis", new LocalDiskOptions { Root = root, Throw = true, Visibility = StorageVisibility.Private });
        await disk.SetVisibilityAsync("p.txt", StorageVisibility.Public);
        await configured.AppendAsync("p.txt", "x");
        Assert.Equal(StorageVisibility.Private, await disk.GetVisibilityAsync("p.txt"));
    }

    // N7: a scope that sets no visibility inherits "unset", so its rewrites keep modes too.
    [Fact]
    public async Task N7_ScopesWithoutAVisibility_KeepModesToo()
    {
        if (OperatingSystem.IsWindows())
            return;
        var services = new ServiceCollection();
        services.AddStorage(o =>
        {
            o.AddLocal("local", v => v.Root = Path.Combine(_dir, "scoped"));
            o.AddScoped("tenant", "local", "tenant");
        });
        await using var provider = services.BuildServiceProvider();
        var tenant = provider.GetRequiredService<IStorageManager>().Disk("tenant");
        await tenant.PutAsync("f.txt", "a", new StorageWriteOptions { Visibility = StorageVisibility.Public });
        await tenant.AppendAsync("f.txt", "b");
        Assert.Equal(StorageVisibility.Public, await tenant.GetVisibilityAsync("f.txt"));
    }

    // ------------------------------------------------------------------------------------------------ N8

    // N8 (expiry-cap mutant, the verifier's P2): an expiry beyond the disk's maximum lifetime is refused.
    [Fact]
    public async Task N8_ExpiryBeyondTheLifetimeCap_IsRefused()
    {
        await using var app = TestApplication.Create(Signed(o => o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; })));
        await app.Services.GetRequiredService<IStorageManager>().Disk("local").PutAsync("x", "secret");
        var now = app.Clock.GetUtcNow();
        string At(TimeSpan ahead) => (now + ahead).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        Assert.Equal(403, (await app.GetAsync(StorageServingM20Tests.HandSign($"/storage/x?expires={At(TimeSpan.FromDays(30))}"))).StatusCode);
        Assert.Equal(403, (await app.GetAsync(StorageServingM20Tests.HandSign($"/storage/x?expires={At(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(5))}"))).StatusCode);
        Assert.Equal(200, (await app.GetAsync(StorageServingM20Tests.HandSign($"/storage/x?expires={At(TimeSpan.FromDays(7))}"))).StatusCode);
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    // N8 (non-regular-file and O_NONBLOCK mutants): a FIFO or a directory under a key is refused without blocking.
    [Fact]
    public async Task N8_FifoAndDirectoryKeys_AreRefusedWithoutBlocking()
    {
        if (!SecureRoot.IsNative)
            return;
        var root = Path.Combine(_dir, "fifo");
        await using var app = TestApplication.Create(Signed(o => o.AddLocal("local", v => { v.Root = root; v.Serve = true; })));
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("dir/inner.txt", "x");
        var fifo = Path.Combine(root, "pipe.txt");
        Assert.Equal(0, MkFifo(fifo, Convert.ToUInt32("600", 8)));

        var exp = app.Clock.GetUtcNow().AddMinutes(5);
        // On a thread of its own: a blocking open would block the in-process request synchronously.
        var pipeUrl = Relative(local.TemporaryUrl("pipe.txt", exp));
        var request = Task.Run(() => app.GetAsync(pipeUrl));
        var finished = await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(5)));
        if (finished != request)
        {
            // Unblock the reader the mutant left waiting, then fail.
            using (new FileStream(fifo, FileMode.Open, FileAccess.Write))
            {
            }
            await request;
            Assert.Fail("Opening a FIFO key blocked the request.");
        }
        Assert.Equal(404, (await request).StatusCode);
        Assert.Equal(404, (await app.GetAsync(Relative(local.TemporaryUrl("dir", exp)))).StatusCode);
        Assert.Null(await local.GetAsync("pipe.txt"));
    }

    // N8 (prefix-boundary mutant): a served prefix matches only at a segment boundary.
    [Fact]
    public async Task N8_ServedPrefix_MatchesOnlyAtASegmentBoundary()
    {
        await using var app = TestApplication.Create(Signed(o =>
        {
            o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; });
            o.AddLocal("two", v => { v.Root = Path.Combine(_dir, "two"); v.Serve = true; v.ServeRoutePrefix = "/storage-two"; });
        }));
        var two = app.Services.GetRequiredService<IStorageManager>().Disk("two");
        await two.PutAsync("f.txt", "two");
        var url = Relative(two.TemporaryUrl("f.txt", app.Clock.GetUtcNow().AddMinutes(5)));
        Assert.StartsWith("/storage-two/", url, StringComparison.Ordinal);
        var response = await app.GetAsync(url);
        response.AssertOk();
        Assert.Equal("two", response.Content);
    }

    // N8 (range start==length mutant): a range starting at the length is unsatisfiable.
    [Fact]
    public async Task N8_RangeStartingAtTheLength_IsUnsatisfiable()
    {
        await using var app = TestApplication.Create(Signed(o => o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; })));
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("five", "12345");
        var url = Relative(local.TemporaryUrl("five", app.Clock.GetUtcNow().AddMinutes(5)));
        (await app.GetAsync(url, [new("Range", "bytes=5-")])).AssertStatus(416).AssertHeader("Content-Range", "bytes */5");
        (await app.GetAsync(url, [new("Range", "bytes=5-9")])).AssertStatus(416);
        var last = await app.GetAsync(url, [new("Range", "bytes=4-")]);
        last.AssertStatus(206);
        Assert.Equal("5", last.Content);
    }

    // ------------------------------------------------------------------------------------------------ N9, N10

    // N9 (the verifier's P4): option names that differ from a reserved name only in case are refused too.
    [Fact]
    public async Task N9_ReservedOptionNames_AreComparedWithoutCase()
    {
        await using var app = TestApplication.Create(Signed(o => o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; })));
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        var exp = app.Clock.GetUtcNow().AddMinutes(5);
        foreach (var name in new[] { "EXPIRES", "Upload", "Signature", "Path", "expires" })
            Assert.Throws<ArgumentException>(() => local.TemporaryUrl("x", exp, new Dictionary<string, string> { [name] = "two" }));
        Assert.Contains("ResponseContentType=text", local.TemporaryUrl("x", exp, new Dictionary<string, string> { ["ResponseContentType"] = "text" }), StringComparison.Ordinal);
    }

    // N10 (the verifier's P3): refusals on the signed route carry nosniff, the sandbox CSP and no-store.
    [Fact]
    public async Task N10_SignedRouteRefusals_CarryTheSecurityHeaders()
    {
        await using var app = TestApplication.Create(Signed(o => o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; })));
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("r.txt", "bytes");
        var exp = app.Clock.GetUtcNow().AddMinutes(5);
        var url = Relative(local.TemporaryUrl("r.txt", exp));
        var refusals = new[]
        {
            await app.GetAsync(url.Replace("r.txt", "p.txt", StringComparison.Ordinal)),
            await app.HeadAsync(url.Replace("r.txt", "p.txt", StringComparison.Ordinal)),
            await app.GetAsync(Relative(local.TemporaryUrl("missing.txt", exp))),
            await app.HeadAsync(Relative(local.TemporaryUrl("missing.txt", exp))),
        };
        Assert.Equal([403, 403, 404, 404], refusals.Select(r => r.StatusCode));
        foreach (var response in refusals)
        {
            Assert.Equal("nosniff", response.Header("X-Content-Type-Options"));
            Assert.Equal("default-src 'none'; style-src 'unsafe-inline'; sandbox", response.Header("Content-Security-Policy"));
            Assert.Equal("no-store, no-cache, must-revalidate, max-age=0", response.Header("Cache-Control"));
        }
    }

    // ------------------------------------------------------------------------------------------------ N12, N13, N14

    // N12: scoped disks over one disk whose prefixes differ only in case are refused (one directory on a
    // case-insensitive volume).
    [Fact]
    public void N12_ScopesDifferingOnlyInCase_AreRefused()
    {
        foreach (var (a, b) in new[] { ("Tenant", "tenant"), ("Tenant", "tenant/a"), ("x/Tenant", "x/tenant/b") })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddStorage(o =>
            {
                o.AddLocal("local", v => v.Root = Path.Combine(_dir, "case"));
                o.AddScoped("a", "local", a);
                o.AddScoped("b", "local", b);
            }));
            Assert.Contains("letter case", ex.Message, StringComparison.Ordinal);
        }

        // Distinct names, the same exact prefix, nesting, and scopes over different disks are fine.
        new ServiceCollection().AddStorage(o =>
        {
            o.AddLocal("local", v => v.Root = Path.Combine(_dir, "case"));
            o.AddLocal("other", v => v.Root = Path.Combine(_dir, "case2"));
            o.AddScoped("a", "local", "tenant");
            o.AddScoped("b", "local", "tenant/sub");
            o.AddScoped("c", "local", "Tenants");
            o.AddScoped("d", "other", "TENANT");
        });
    }

    // N12 (recheck R1): a disk's own Prefix and its root take part in the check, not only scopes over one disk name.
    [Fact]
    public void N12_DiskPrefixesAndRoots_AreComparedToo()
    {
        var root = Path.Combine(_dir, "case");
        var refused = new Action<StorageOptions>[]
        {
            // A disk with its own Prefix and a scope over another disk on the same root.
            o => { o.AddLocal("tenantDisk", v => { v.Root = root; v.Prefix = "Tenant"; }); o.AddLocal("local", v => v.Root = root); o.AddScoped("t", "local", "tenant"); },
            // Two disks with their own prefixes on one root.
            o => { o.AddLocal("a", v => { v.Root = root; v.Prefix = "Tenant"; }); o.AddLocal("b", v => { v.Root = root; v.Prefix = "tenant/x"; }); },
            // A scope over a Prefix disk against a disk whose root is that location in another case.
            o => { o.AddLocal("p", v => { v.Root = root; v.Prefix = "t0"; }); o.AddScoped("s", "p", "Inner"); o.AddLocal("q", v => v.Root = Path.Combine(root, "t0", "inner")); },
            // Two roots that differ only in case.
            o => { o.AddLocal("a", v => v.Root = Path.Combine(_dir, "Media")); o.AddLocal("b", v => v.Root = Path.Combine(_dir, "media")); },
        };
        foreach (var configure in refused)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddStorage(configure));
            Assert.Contains("letter case", ex.Message, StringComparison.Ordinal);
        }

        new ServiceCollection().AddStorage(o =>
        {
            o.AddLocal("p", v => { v.Root = root; v.Prefix = "t0"; });
            o.AddScoped("s", "p", "t1");
            o.AddLocal("local", v => v.Root = root);
            o.AddScoped("t", "local", "t0/t1/x");
            o.AddLocal("public", v => v.Root = root);
            o.AddLocal("elsewhere", v => { v.Root = Path.Combine(_dir, "other"); v.Prefix = "T0"; });
        });
    }

    // N13: one refused openat2 disables the fast path only when the call itself is unavailable.
    [Fact]
    public void N13_Openat2IsDisabled_OnlyWhenTheCallItselfIsUnavailable()
    {
        if (!OperatingSystem.IsLinux() || !SecureRoot.IsNative)
            return;
        var path = Path.Combine(_dir, "handle");
        File.WriteAllText(path, "");
        using var dir = File.OpenHandle(path);
        static bool Works(Microsoft.Win32.SafeHandles.SafeFileHandle _) => true;
        static bool Fails(Microsoft.Win32.SafeHandles.SafeFileHandle _) => false;

        Assert.True(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.ENOSYS, dir, Works));
        Assert.True(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.E2BIG, dir, Works));
        Assert.False(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.EPERM, dir, Works));
        Assert.True(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.EPERM, dir, Fails));
        Assert.False(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.EINVAL, dir, Works));
        Assert.True(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.EINVAL, dir, Fails));
        Assert.False(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.ELOOP, dir, Fails));
        Assert.False(SecureRoot.Native.DisablesOpenat2(SecureRoot.Native.EXDEV, dir, Fails));
    }

    // N14: a write lands in the directory that was opened. A parent moved outside the disk while the write is in
    // progress takes the new file with it (documented in the decision record); a link is still never followed.
    [Fact]
    public async Task N14_ParentMovedOutsideTheRootMidWrite_ReceivesTheFile()
    {
        if (!SecureRoot.IsNative)
            return;
        var root = Path.Combine(_dir, "root");
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside")).FullName;
        using var disk = new LocalDisk("local", new LocalDiskOptions { Root = root, Throw = true });
        await disk.PutAsync("sub/existing", "x");
        var moved = Path.Combine(outside, "sub");

        Assert.True(await disk.WriteStreamAsync("sub/f", new MoveOnFirstRead(Path.Combine(root, "sub"), moved, "payload"u8.ToArray())));

        Assert.Equal("payload", File.ReadAllText(Path.Combine(moved, "f")));
        Assert.False(File.Exists(Path.Combine(root, "sub", "f")));
        Assert.False(await disk.ExistsAsync("sub/f"));
    }

    private sealed class MoveOnFirstRead(string from, string to, byte[] payload) : Stream
    {
        private int _position;
        private bool _moved;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_moved)
            {
                Directory.Move(from, to);
                _moved = true;
            }
            var n = Math.Min(count, payload.Length - _position);
            Array.Copy(payload, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------------------------------------ If-Range clock

    // Nit: If-Range's "settled Last-Modified" check uses the application's clock, not the system clock.
    [Fact]
    public async Task IfRange_UsesTheApplicationClock()
    {
        await using var app = TestApplication.Create(Signed(o => o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; })));
        var local = app.Services.GetRequiredService<IStorageManager>().Disk("local");
        await local.PutAsync("r.txt", "local");
        var modified = DateTimeOffset.UtcNow.AddMinutes(-10);
        modified = DateTimeOffset.FromUnixTimeSeconds(modified.ToUnixTimeSeconds());
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "root", "r.txt"), modified.UtcDateTime);
        var date = modified.ToString("R", CultureInfo.InvariantCulture);

        // By the application's clock the file was modified this very second: not yet a strong validator.
        app.Clock.TravelTo(modified);
        var url = Relative(local.TemporaryUrl("r.txt", modified.AddMinutes(5)));
        var unsettled = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", date)]);
        unsettled.AssertOk();
        Assert.Equal("local", unsettled.Content);

        app.Clock.TravelTo(modified.AddSeconds(5));
        var settled = await app.GetAsync(url, [new("Range", "bytes=0-2"), new("If-Range", date)]);
        settled.AssertStatus(206);
        Assert.Equal("loc", settled.Content);
    }
}
