using LaraNet.Core.Hosting;
using LaraNet.Storage;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using StorageFake = LaraNet.Testing.Fakes.Storage;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Review findings 22, 35 and 36: scoped disks inherit their parent's settings the way FilesystemManager.php:314–345
/// does, follow the parent through Fake, Set and Purge, keep their own callbacks, and fakes unwind and isolate cleanly.
/// </summary>
public sealed class StorageScopesAndFakesM20Tests : IDisposable
{
    private readonly string _dir = StorageTestSupport.CreateTempDir("m20-scope-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_dir);

    private TestApplication App(Action<StorageOptions>? more = null)
        => TestApplication.Create(Application.Configure().WithServices(s => s.AddStorage(o =>
        {
            o.AddLocal("local", v => v.Root = Path.Combine(_dir, "root"));
            o.AddPublic("public", v => v.Root = Path.Combine(_dir, "pub"));
            o.AddScoped("tenant", "local", "tenant");
            o.AddScoped("pubtenant", "public", "tenant");
            more?.Invoke(o);
        })));

    // Finding 22: an unspecified scope over public inherits public visibility, for every write path.
    [Fact]
    public async Task Finding22_ScopeInheritsParentVisibility_OnEveryWritePath()
    {
        if (OperatingSystem.IsWindows())
            return;
        await using var app = App();
        var scope = app.Services.GetRequiredService<IStorageManager>().Disk("pubtenant");
        await scope.PutAsync("file", "ok");
        await scope.AppendAsync("appended", "a");
        await scope.PrependAsync("prepended", "p");
        await scope.CopyAsync("file", "copied");
        foreach (var path in new[] { "file", "appended", "prepended", "copied" })
            Assert.Equal(StorageVisibility.Public, await scope.GetVisibilityAsync(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(Path.Combine(_dir, "pub", "tenant", "file")));
    }

    // Finding 22: explicit scope settings override the parent; unspecified ones inherit.
    [Fact]
    public async Task Finding22_ScopeOverrides_ThrowAndVisibility_ButInheritsTheRest()
    {
        await using var app = App(o =>
        {
            o.AddScoped("strict", "local", "tenant", s => s.Throw = true);
            o.AddScoped("privatepub", "public", "private", s => s.Visibility = StorageVisibility.Private);
        });
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await Assert.ThrowsAnyAsync<StorageException>(() => storage.Disk("strict").GetAsync("missing"));
        Assert.Null(await storage.Disk("tenant").GetAsync("missing"));
        await storage.Disk("privatepub").PutAsync("x", "y");
        Assert.Equal(StorageVisibility.Private, await storage.Disk("privatepub").GetVisibilityAsync("x"));
        Assert.Equal("/storage/tenant/a.txt", storage.Disk("pubtenant").Url("a.txt"));
    }

    // Finding 22: a scope resolved before a fake follows the fake, and comes back after it.
    [Fact]
    public async Task Finding22_35_CachedScope_FollowsTheParentThroughFakeSetAndPurge()
    {
        await using var app = App();
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var tenant = storage.Disk("tenant");
        await storage.Disk("local").PutAsync("tenant/real", "secret");
        Assert.Equal("secret", await tenant.GetStringAsync("real"));

        using (var fake = StorageFake.Fake(app, "local"))
        {
            Assert.Null(await tenant.GetStringAsync("real"));
            Assert.Null(await storage.Disk("tenant").GetStringAsync("real"));
            await tenant.PutAsync("during", "fake");
            fake.AssertExists("tenant/during");
        }
        Assert.Equal("secret", await tenant.GetStringAsync("real"));
        Assert.False(await tenant.ExistsAsync("during"));

        var replacement = storage.Build(Path.Combine(_dir, "replacement"));
        storage.Set("local", replacement);
        Assert.Null(await tenant.GetStringAsync("real"));
        await replacement.PutAsync("tenant/new", "replaced");
        Assert.Equal("replaced", await tenant.GetStringAsync("new"));

        storage.Purge("local");
        Assert.Equal("secret", await tenant.GetStringAsync("real"));
    }

    // Finding 22: a scope's temporary URL callback is its own.
    [Fact]
    public async Task Finding22_ScopeCallbacks_DoNotLeakIntoTheParent()
    {
        await using var app = App(o => o.AddLocal("served", v => { v.Root = Path.Combine(_dir, "served"); v.Serve = true; }));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var scope = storage.Build(new ScopedDiskOptions { Disk = "local", Prefix = "cb" });
        scope.BuildTemporaryUrlsUsing((path, _, _) => "https://scope.example/" + path);
        Assert.Equal("https://scope.example/a.txt", scope.TemporaryUrl("a.txt", DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.ThrowsAny<Exception>(() => storage.Disk("local").TemporaryUrl("a.txt", DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    // Finding 22: purging disposes what the manager created, and wrappers are disposable.
    [Fact]
    public async Task Finding22_Purge_DisposesCreatedDisks_AndWrappersAreDisposable()
    {
        await using var app = App(o => o.AddLocal("ro", v => { v.Root = Path.Combine(_dir, "root"); v.ReadOnly = true; }));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        Assert.IsAssignableFrom<IDisposable>(storage.Disk("ro"));
        Assert.IsAssignableFrom<IDisposable>(storage.Disk("tenant"));
        var first = storage.Disk("local");
        storage.Purge("local");
        Assert.NotSame(first, storage.Disk("local"));
    }

    // Finding 35: disposing fakes out of order never exposes the real disk or restores a disposed fake.
    [Fact]
    public async Task Finding35_FakesUnwindOnlyTheLiveOverride()
    {
        await using var app = App();
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var real = storage.Disk("public");
        var outer = StorageFake.Fake(app, "public");
        var inner = StorageFake.Fake(app, "public");
        outer.Dispose();
        Assert.Same(inner, storage.Disk("public"));
        inner.Dispose();
        Assert.Same(real, storage.Disk("public"));
    }

    // Finding 35: persistent roots are per application and per exact disk name; configure cannot move the root.
    [Fact]
    public async Task Finding35_PersistentRoots_AreCollisionResistant_AndOwned()
    {
        await using var app = App(o =>
        {
            o.AddLocal("a/b", v => v.Root = Path.Combine(_dir, "ab1"));
            o.AddLocal("a_b", v => v.Root = Path.Combine(_dir, "ab2"));
        });
        var first = StorageFake.PersistentFake(app, "a/b");
        var second = StorageFake.PersistentFake(app, "a_b");
        try
        {
            Assert.NotEqual(first.Root, second.Root);
        }
        finally
        {
            first.Dispose();
            second.Dispose();
            StorageTestSupport.SafeDeleteDir(first.Root);
            StorageTestSupport.SafeDeleteDir(second.Root);
        }
        Assert.ThrowsAny<InvalidOperationException>(() => StorageFake.Fake(app, "local", o => o.Root = Path.Combine(_dir, "moved")));
    }

    // Finding 36: the fake installs Laravel's temporary URL builders and keeps the original throw setting.
    [Fact]
    public async Task Finding36_Fake_HasUrlBuilders_AndKeepsThrow()
    {
        await using var app = App(o => o.AddLocal("strict", v => { v.Root = Path.Combine(_dir, "strict"); v.Throw = true; }));
        using var fake = StorageFake.Fake(app, "strict");
        var expiration = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);
        Assert.EndsWith("/a.txt?expiration=1900000000", fake.TemporaryUrl("a.txt", expiration));
        var upload = fake.TemporaryUploadUrl("a.txt", expiration);
        Assert.EndsWith("/a.txt?upload=1&expiration=1900000000", upload.Url);
        await Assert.ThrowsAnyAsync<StorageException>(() => fake.GetAsync("missing"));
    }

    // Finding 36: assertDirectoryEmpty checks files only, like Laravel.
    [Fact]
    public async Task Finding36_AssertDirectoryEmpty_IgnoresEmptySubdirectories()
    {
        await using var app = App();
        using var fake = StorageFake.Fake(app, "local");
        await fake.MakeDirectoryAsync("box/empty-child");
        fake.AssertDirectoryEmpty("box");
        await fake.PutAsync("box/empty-child/file", "x");
        Assert.ThrowsAny<Exception>(() => fake.AssertDirectoryEmpty("box"));
    }

    // Finding 36: fake images follow the requested format; Create reports a size without allocating it.
    [Theory]
    [InlineData("photo.jpg", "image/jpeg")]
    [InlineData("photo.jpeg", "image/jpeg")]
    [InlineData("anim.gif", "image/gif")]
    [InlineData("pic.webp", "image/webp")]
    [InlineData("pic.png", "image/png")]
    [InlineData("pic.bmp", "image/bmp")]
    public void Finding36_FakeImages_MatchTheirExtension(string name, string mime)
    {
        var file = UploadedFileFake.Image(name, 21, 13);
        using var stream = file.OpenReadStream();
        var head = new byte[64];
        var read = stream.Read(head);
        Assert.Equal(mime, StorageMimeDetector.Detect(null, head.AsSpan(0, read)));
        var validation = LaraNet.Core.Validation.ValidationFile.FromFormFile(file);
        Assert.Equal((21, 13), validation.Dimensions());
    }

    [Fact]
    public void Finding36_Create_ReportsTheSizeWithoutAllocatingIt()
    {
        var file = UploadedFileFake.Create("big.pdf", kilobytes: 512 * 1024);
        Assert.Equal(512L * 1024 * 1024, file.Length);
        using var stream = file.OpenReadStream();
        Assert.Equal(0, stream.Length);
    }
}
