using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using LaraNet.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed record SampleConfigPayload(string Name, int Version);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SampleConfigPayload))]
internal sealed partial class StorageTestJsonContext : JsonSerializerContext;

public sealed class LocalDiskM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-local-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    private LocalDisk CreateDisk(Action<LocalDiskOptions>? configure = null)
    {
        var opts = new LocalDiskOptions { Root = _root };
        configure?.Invoke(opts);
        return new LocalDisk("local", opts);
    }

    [Fact]
    public async Task Put_Get_Exists_Missing_Delete_And_ReadAndDelete()
    {
        var disk = CreateDisk();

        Assert.False(await disk.ExistsAsync("hello.txt"));
        Assert.True(await disk.MissingAsync("hello.txt"));
        Assert.True(await disk.FileMissingAsync("hello.txt"));

        Assert.True(await disk.PutAsync("hello.txt", "Hello LaraNet!"));
        Assert.True(await disk.ExistsAsync("hello.txt"));
        Assert.True(await disk.FileExistsAsync("hello.txt"));
        Assert.False(await disk.DirectoryExistsAsync("hello.txt"));
        Assert.Equal("Hello LaraNet!", await disk.GetStringAsync("hello.txt"));
        Assert.Equal(Encoding.UTF8.GetBytes("Hello LaraNet!"), await disk.GetAsync("hello.txt"));
        Assert.Equal(14, await disk.SizeAsync("hello.txt"));

        var readAndDeleted = await disk.ReadAndDeleteAsync("hello.txt");
        Assert.Equal("Hello LaraNet!", Encoding.UTF8.GetString(readAndDeleted!));
        Assert.True(await disk.MissingAsync("hello.txt"));

        // Deleting a missing file returns true (Flysystem 3 semantics).
        Assert.True(await disk.DeleteAsync("does-not-exist.txt"));
    }

    [Fact]
    public async Task JsonAsync_ReadsSourceGeneratedTypeAndJsonDocument()
    {
        var disk = CreateDisk();
        await disk.PutAsync("config.json", "{\"name\":\"laranet\",\"version\":20}");

        var typed = await disk.JsonAsync("config.json", StorageTestJsonContext.Default.SampleConfigPayload);
        Assert.NotNull(typed);
        Assert.Equal("laranet", typed.Name);
        Assert.Equal(20, typed.Version);

        using var doc = await disk.JsonAsync("config.json");
        Assert.NotNull(doc);
        Assert.Equal("laranet", doc.RootElement.GetProperty("name").GetString());

        await disk.PutAsync("broken.json", "{not json");
        Assert.Null(await disk.JsonAsync("broken.json", StorageTestJsonContext.Default.SampleConfigPayload));
        Assert.Null(await disk.JsonAsync("missing.json"));
    }

    [Fact]
    public async Task Prepend_Append_Copy_Move_And_DeleteMultiple()
    {
        var disk = CreateDisk();

        Assert.True(await disk.PrependAsync("log.txt", "line2"));
        Assert.Equal("line2", await disk.GetStringAsync("log.txt"));

        Assert.True(await disk.PrependAsync("log.txt", "line1"));
        Assert.True(await disk.AppendAsync("log.txt", "line3"));
        Assert.Equal("line1\nline2\nline3", await disk.GetStringAsync("log.txt"));

        Assert.True(await disk.CopyAsync("log.txt", "backup/log.txt"));
        Assert.Equal("line1\nline2\nline3", await disk.GetStringAsync("backup/log.txt"));

        Assert.True(await disk.MoveAsync("backup/log.txt", "archive/log.txt"));
        Assert.True(await disk.MissingAsync("backup/log.txt"));
        Assert.True(await disk.ExistsAsync("archive/log.txt"));

        Assert.True(await disk.DeleteAsync(["log.txt", "archive/log.txt"]));
        Assert.True(await disk.MissingAsync("log.txt"));
        Assert.True(await disk.MissingAsync("archive/log.txt"));
    }

    [Fact]
    public async Task Metadata_Size_LastModified_MimeType_Checksum()
    {
        var disk = CreateDisk();
        await disk.PutAsync("hello.txt", "hello world");

        Assert.Equal(11, await disk.SizeAsync("hello.txt"));
        Assert.True(await disk.LastModifiedAsync("hello.txt") > 1_700_000_000);
        Assert.Equal("text/plain", await disk.MimeTypeAsync("hello.txt"));
        Assert.Equal("5eb63bbbe01eeed093cb22bb8f5acdc3", await disk.ChecksumAsync("hello.txt", "md5"));
        Assert.Equal("2aae6c35c94fcfb415dbe95f408b9ce91ee846ed", await disk.ChecksumAsync("hello.txt", "sha1"));
        Assert.Equal("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9", await disk.ChecksumAsync("hello.txt", "sha256"));
    }

    [Fact]
    public async Task Directories_Files_AllFiles_AllDirectories_MakeAndDeleteDirectory()
    {
        var disk = CreateDisk();

        Assert.True(await disk.MakeDirectoryAsync("a/b/c"));
        Assert.True(await disk.DirectoryExistsAsync("a/b/c"));
        Assert.False(await disk.DirectoryMissingAsync("a/b"));

        await disk.PutAsync("root.txt", "r");
        await disk.PutAsync("a/one.txt", "1");
        await disk.PutAsync("a/b/two.txt", "2");
        await disk.PutAsync("a/b/c/three.txt", "3");

        Assert.Equal(["root.txt"], await disk.FilesAsync());
        Assert.Equal(["a/b/c/three.txt", "a/b/two.txt", "a/one.txt", "root.txt"], await disk.AllFilesAsync());
        Assert.Equal(["a/one.txt"], await disk.FilesAsync("a"));
        Assert.Equal(["a/b/c/three.txt", "a/b/two.txt", "a/one.txt"], await disk.AllFilesAsync("a"));

        Assert.Equal(["a"], await disk.DirectoriesAsync());
        Assert.Equal(["a", "a/b", "a/b/c"], await disk.AllDirectoriesAsync());

        Assert.True(await disk.DeleteDirectoryAsync("a/b"));
        Assert.True(await disk.DirectoryMissingAsync("a/b"));
        Assert.Equal(["a/one.txt", "root.txt"], await disk.AllFilesAsync());
    }

    [Fact]
    public async Task Visibility_MapsToUnixPermissions_And_RetainVisibilityOnCopy()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        var disk = CreateDisk(o => o.Visibility = StorageVisibility.Private);
        await disk.PutAsync("secret.txt", "shh");
        Assert.Equal(StorageVisibility.Private, await disk.GetVisibilityAsync("secret.txt"));
        Assert.Equal(disk.Options is LocalDiskOptions l ? l.Permissions.FilePrivate : default, File.GetUnixFileMode(disk.Path("secret.txt")));

        Assert.True(await disk.SetVisibilityAsync("secret.txt", StorageVisibility.Public));
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("secret.txt"));
        Assert.Equal(((LocalDiskOptions)disk.Options).Permissions.FilePublic, File.GetUnixFileMode(disk.Path("secret.txt")));

        await disk.CopyAsync("secret.txt", "copied.txt");
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("copied.txt"));
    }

    [Fact]
    public async Task ThrowOption_ControlsMissingFileBehavior()
    {
        var silent = CreateDisk(o => o.Throw = false);
        Assert.Null(await silent.GetAsync("nope.txt"));
        Assert.False(await silent.CopyAsync("nope.txt", "dst.txt"));

        var strict = CreateDisk(o => o.Throw = true);
        await Assert.ThrowsAsync<StorageException>(() => strict.GetAsync("nope.txt"));
        await Assert.ThrowsAsync<StorageException>(() => strict.CopyAsync("nope.txt", "dst.txt"));
    }

    [Fact]
    public async Task StorageManager_Disk_Drive_Cloud_Build_Set_Purge_Extend()
    {
        var dirA = StorageTestSupport.CreateTempDir("m20-mgr-a-");
        var dirB = StorageTestSupport.CreateTempDir("m20-mgr-b-");
        try
        {
            var services = new ServiceCollection();
            services.AddStorage(s =>
            {
                s.Default = "local";
                s.DefaultCloud = "cloud";
                s.AddLocal("local", o => o.Root = dirA);
                s.AddLocal("cloud", o => o.Root = dirB);
                s.Extend("custom", (_, cfg) => new LocalDisk("custom", new LocalDiskOptions { Root = dirB }));
                s.AddDisk("mycustom", new CustomDiskOptions("custom"));
            });

            using var sp = services.BuildServiceProvider();
            var storage = sp.GetRequiredService<IStorageManager>();

            await storage.PutAsync("via-default.txt", "hello");
            Assert.Equal("hello", await storage.Disk("local").GetStringAsync("via-default.txt"));
            Assert.Same(storage.Disk("local"), storage.Drive("local"));

            await storage.Cloud().PutAsync("cloud.txt", "sky");
            Assert.Equal("sky", await storage.Disk("mycustom").GetStringAsync("cloud.txt"));

            var onDemand = storage.Build(dirA);
            Assert.Equal("hello", await onDemand.GetStringAsync("via-default.txt"));

            storage.Purge("local");
            Assert.Equal("hello", await storage.Disk("local").GetStringAsync("via-default.txt"));

            var replacement = storage.Build(dirB);
            storage.Set("local", replacement);
            Assert.True(await storage.Disk("local").ExistsAsync("cloud.txt"));

            storage.ForgetDisk(["local", "cloud"]);
            Assert.True(await storage.Disk("local").ExistsAsync("via-default.txt"));
        }
        finally
        {
            StorageTestSupport.SafeDeleteDir(dirA);
            StorageTestSupport.SafeDeleteDir(dirB);
        }
    }
}
