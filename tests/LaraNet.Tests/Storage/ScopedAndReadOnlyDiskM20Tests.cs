using LaraNet.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed class ScopedAndReadOnlyDiskM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-scoped-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    [Fact]
    public async Task ScopedDisk_PrefixesOperations_UnscopesListings_AndBlocksEscape()
    {
        var services = new ServiceCollection();
        services.AddStorage(s =>
        {
            s.AddLocal("base", o => o.Root = _root);
            s.AddScoped("avatars", "base", prefix: "users/avatars");
        });
        using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IStorageManager>();

        var baseDisk = storage.Disk("base");
        var scoped = storage.Disk("avatars");

        await baseDisk.PutAsync("outside.txt", "secret");
        await scoped.PutAsync("alice.png", "png-data");
        await scoped.PutAsync("nested/bob.png", "bob-data");

        Assert.True(await baseDisk.FileExistsAsync("users/avatars/alice.png"));
        Assert.Equal(["alice.png"], await scoped.FilesAsync());
        Assert.Equal(["alice.png", "nested/bob.png"], await scoped.AllFilesAsync());
        Assert.Equal(["nested"], await scoped.DirectoriesAsync());

        // Traversal out of scoped prefix is rejected.
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => scoped.GetAsync("../../outside.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => scoped.PutAsync("../escape.txt", "bad"));
    }

    [Fact]
    public async Task ReadOnlyDisk_AllowsReads_AndBlocksAllWrites()
    {
        var seed = new LocalDisk("seed", new LocalDiskOptions { Root = _root });
        await seed.PutAsync("readme.txt", "read only");

        var services = new ServiceCollection();
        services.AddStorage(s =>
        {
            s.AddLocal("ro-silent", o => { o.Root = _root; o.ReadOnly = true; o.Throw = false; });
            s.AddLocal("ro-strict", o => { o.Root = _root; o.ReadOnly = true; o.Throw = true; });
        });
        using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IStorageManager>();

        var silent = storage.Disk("ro-silent");
        Assert.Equal("read only", await silent.GetStringAsync("readme.txt"));
        Assert.False(await silent.PutAsync("new.txt", "x"));
        Assert.False(await silent.DeleteAsync("readme.txt"));
        Assert.False(await silent.CopyAsync("readme.txt", "copy.txt"));
        Assert.False(await silent.MoveAsync("readme.txt", "moved.txt"));
        Assert.False(await silent.MakeDirectoryAsync("sub"));
        Assert.False(await silent.DeleteDirectoryAsync("sub"));
        Assert.Null(await silent.ReadAndDeleteAsync("readme.txt"));
        Assert.True(await seed.FileExistsAsync("readme.txt"));

        var strict = storage.Disk("ro-strict");
        await Assert.ThrowsAsync<StorageReadOnlyException>(() => strict.PutAsync("new.txt", "x"));
        await Assert.ThrowsAsync<StorageReadOnlyException>(() => strict.DeleteAsync("readme.txt"));
        Assert.Throws<StorageReadOnlyException>(() => strict.TemporaryUploadUrl("new.txt", DateTimeOffset.UtcNow.AddMinutes(5)));
    }
}
