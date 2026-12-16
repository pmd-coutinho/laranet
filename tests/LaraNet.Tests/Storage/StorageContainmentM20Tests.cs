using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Review findings 1–4 and 13: containment is enforced through trusted directory handles, never by comparing
/// resolved path strings. Symlinks inside a disk root are never followed. Every case below reproduces a probe from
/// the M20 review (probe.log, more3.log, forms.log) that read or wrote outside the disk on the first implementation.
/// </summary>
public sealed class StorageContainmentM20Tests : IDisposable
{
    private readonly string _dir = StorageTestSupport.CreateTempDir("m20-contain-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_dir);

    private string Root => Path.Combine(_dir, "root");
    private string Outside => Path.Combine(_dir, "outside");

    private LocalDisk Disk(bool throwOnError = true)
    {
        Directory.CreateDirectory(Root);
        return new LocalDisk("local", new LocalDiskOptions { Root = Root, Throw = throwOnError });
    }

    private void WriteOutsideMarker()
    {
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Path.Combine(Outside, "test"), "outside");
    }

    // Finding 1: a file link whose target passes through a directory link that leaves the root.
    [Fact]
    public async Task Finding01_IndirectSymlinkChain_DoesNotEscapeTheRoot()
    {
        WriteOutsideMarker();
        var disk = Disk();
        Directory.CreateSymbolicLink(Path.Combine(Root, "direct"), Outside);
        File.CreateSymbolicLink(Path.Combine(Root, "indirect"), Path.Combine(Root, "direct", "test"));

        await Assert.ThrowsAnyAsync<StorageException>(() => disk.GetAsync("indirect"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.GetAsync("direct/test"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.ReadStreamAsync("indirect"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.PutAsync("indirect", "overwritten"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.SizeAsync("indirect"));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(Outside, "test")));
        Assert.DoesNotContain("indirect", await disk.AllFilesAsync());
        Assert.DoesNotContain("direct", await disk.AllDirectoriesAsync());
    }

    // Finding 1: a link that stays inside the root is still never followed (policy: no symlinks inside a disk).
    [Fact]
    public async Task Finding01_InternalSymlinks_AreNotFollowed_AndListingSkipsThem()
    {
        var disk = Disk();
        await disk.PutAsync("real/file.txt", "real");
        File.CreateSymbolicLink(Path.Combine(Root, "alias.txt"), Path.Combine(Root, "real", "file.txt"));
        Directory.CreateSymbolicLink(Path.Combine(Root, "aliasdir"), Path.Combine(Root, "real"));

        await Assert.ThrowsAnyAsync<StorageException>(() => disk.GetAsync("alias.txt"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.GetAsync("aliasdir/file.txt"));
        Assert.Equal(["real/file.txt"], await disk.AllFilesAsync());
        Assert.Equal(["real"], await disk.AllDirectoriesAsync());
    }

    // Finding 1: the root is opened once; swapping the root directory for a link afterwards changes nothing.
    [Fact]
    public async Task Finding01_RootSwappedAfterConstruction_KeepsUsingTheOriginalDirectory()
    {
        WriteOutsideMarker();
        var disk = Disk();
        await disk.PutAsync("test", "inside");

        Directory.Move(Root, Root + "-moved");
        Directory.CreateSymbolicLink(Root, Outside);

        Assert.Equal("inside", await disk.GetStringAsync("test"));
        await disk.PutAsync("written", "x");
        Assert.False(File.Exists(Path.Combine(Outside, "written")));
        Assert.True(File.Exists(Path.Combine(Root + "-moved", "written")));
    }

    // Finding 2: a prepared response keeps the handle it opened; swapping the parent before the body is written
    // cannot redirect the bytes.
    [Fact]
    public async Task Finding02_DeferredResponse_NeverServesAnotherFile()
    {
        WriteOutsideMarker();
        var disk = Disk();
        await disk.PutAsync("delayed/test", "regular");
        var pending = await disk.ResponseAsync("delayed/test");

        // The body is read from a second open when the response is written (verification N5). The directory was
        // swapped for a link to a file outside the disk in between: that open refuses the link, and nothing is sent.
        Directory.Move(Path.Combine(Root, "delayed"), Path.Combine(Root, "old"));
        Directory.CreateSymbolicLink(Path.Combine(Root, "delayed"), Outside);

        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        await Assert.ThrowsAnyAsync<StorageException>(() => pending.WriteToAsync(context.Response, default));
        Assert.DoesNotContain("outside", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));

        // Once the same file is reachable again, a prepared response sends it.
        Directory.Delete(Path.Combine(Root, "delayed"));
        Directory.Move(Path.Combine(Root, "old"), Path.Combine(Root, "delayed"));
        var again = new DefaultHttpContext();
        again.Request.Method = "GET";
        again.Response.Body = new MemoryStream();
        await pending.WriteToAsync(again.Response, default);
        Assert.Equal("regular", Encoding.UTF8.GetString(((MemoryStream)again.Response.Body).ToArray()));
        Assert.Equal(7, again.Response.ContentLength);
    }

    // Finding 13: a failed write leaves no partial file; the old object survives a failed replacement.
    [Fact]
    public async Task Finding13_FailedWrite_LeavesNoPartialFile_AndKeepsTheOldObject()
    {
        var disk = Disk(throwOnError: false);
        Assert.False(await disk.WriteStreamAsync("failed", new FailingStream(5 * 1024 * 1024)));
        Assert.False(File.Exists(Path.Combine(Root, "failed")));
        Assert.Empty(Directory.GetFileSystemEntries(Root));

        await disk.PutAsync("kept", "original");
        Assert.False(await disk.WriteStreamAsync("kept", new FailingStream(1024)));
        Assert.Equal("original", await disk.GetStringAsync("kept"));
        Assert.Equal(["kept"], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName));
    }

    // Finding 13: cancellation propagates instead of turning into false.
    [Fact]
    public async Task Finding13_Cancellation_PropagatesAsOperationCanceled()
    {
        var disk = Disk(throwOnError: false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            disk.WriteStreamAsync("cancelled", new MemoryStream([1, 2, 3]), ct: new CancellationToken(true)));
        Assert.False(File.Exists(Path.Combine(Root, "cancelled")));
    }

    // Finding 13: the file is private from the moment it exists, and new directories get the configured mode,
    // including names beginning with two dots.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Finding13_NewFilesAndDirectories_GetTheConfiguredModes()
    {
        if (OperatingSystem.IsWindows())
            return;
        var disk = new LocalDisk("local", new LocalDiskOptions { Root = Root, Throw = true });
        await disk.PutAsync("..hidden/deeper/file.txt", "x");
        var dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(dirMode, File.GetUnixFileMode(Path.Combine(Root, "..hidden")));
        Assert.Equal(dirMode, File.GetUnixFileMode(Path.Combine(Root, "..hidden", "deeper")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Root, "..hidden", "deeper", "file.txt")));

        var sawWiderMode = false;
        var source = new ObservingStream(4 * 1024 * 1024, () =>
        {
            foreach (var entry in Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
            {
                if ((File.GetUnixFileMode(entry) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0)
                    sawWiderMode = true;
            }
        });
        Assert.True(await disk.WriteStreamAsync("observed.bin", source));
        Assert.False(sawWiderMode, "A partially written private file was readable by group or others.");
    }

    // Finding 3: a link inside a tenant to a sibling tenant passes nothing; an empty scope is refused.
    [Fact]
    public async Task Finding03_ScopedDisk_CannotReachSiblingsThroughLinks()
    {
        await using var app = TestApplication.Create(Application.Configure().WithServices(s => s.AddStorage(o =>
        {
            o.AddLocal("local", v => v.Root = Root);
            o.AddScoped("tenant", "local", "tenant");
        })));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var local = storage.Disk("local");
        var tenant = storage.Disk("tenant");
        await local.PutAsync("sibling/test", "sibling");
        await tenant.PutAsync("own.txt", "own");
        Directory.CreateSymbolicLink(Path.Combine(Root, "tenant", "alias"), Path.Combine(Root, "sibling"));

        await Assert.ThrowsAnyAsync<StorageException>(() => tenant.GetAsync("alias/test"));
        Assert.Equal(["own.txt"], await tenant.AllFilesAsync());
        Assert.Empty(await tenant.AllFilesAsync("alias"));
        await Assert.ThrowsAnyAsync<StorageException>(() => tenant.PutAsync("alias/new", "test"));
        Assert.False(await local.ExistsAsync("sibling/new"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("./")]
    [InlineData("//.//")]
    public async Task Finding03_EmptyOrNormalizedEmptyScopePrefix_IsRejected(string prefix)
    {
        await using var app = TestApplication.Create(Application.Configure().WithServices(s => s.AddStorage(o =>
        {
            o.AddLocal("local", v => v.Root = Root);
            o.AddDisk("noscope", new ScopedDiskOptions { Disk = "local", Prefix = prefix });
        })));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("sibling/test", "parent");
        Assert.ThrowsAny<Exception>(() => storage.Disk("noscope"));
        Assert.ThrowsAny<Exception>(() => storage.Build(new ScopedDiskOptions { Disk = "local", Prefix = prefix }));
    }

    // Finding 4: storage:link refuses a link parent reached through a symlink.
    [Fact]
    public void Finding04_StorageLink_RefusesSymlinkedAncestors()
    {
        WriteOutsideMarker();
        Directory.CreateDirectory(Root);
        Directory.CreateSymbolicLink(Path.Combine(Root, "direct"), Outside);
        var options = new StorageOptions();
        options.Links[Path.Combine(Root, "direct", "exposed")] = Path.Combine(_dir, "pub");

        Assert.ThrowsAny<Exception>(() => StorageLinkCommand.Run(options));
        Assert.False(Directory.Exists(Path.Combine(Outside, "exposed")));
    }

    // Finding 4: the static handler follows the intended public/storage mount and nothing beneath it.
    [Fact]
    public async Task Finding04_StaticFiles_FollowOnlyTheStorageMount()
    {
        WriteOutsideMarker();
        var pub = Path.Combine(_dir, "public");
        var storageRoot = Path.Combine(_dir, "storage-public");
        Directory.CreateDirectory(pub);
        Directory.CreateDirectory(Path.Combine(storageRoot, "covers"));
        File.WriteAllText(Path.Combine(storageRoot, "covers", "real.txt"), "public cover");
        File.CreateSymbolicLink(Path.Combine(storageRoot, "link.txt"), Path.Combine(Outside, "test"));
        Directory.CreateSymbolicLink(Path.Combine(storageRoot, "linkdir"), Outside);
        File.WriteAllText(Path.Combine(storageRoot, "covers", "zipped.txt"), "plain");
        File.CreateSymbolicLink(Path.Combine(storageRoot, "covers", "zipped.txt.gz"), Path.Combine(Outside, "test"));
        Directory.CreateSymbolicLink(Path.Combine(pub, "elsewhere"), Outside);

        var storageOptions = new StorageOptions();
        storageOptions.AddPublic("public", o => o.Root = storageRoot);
        storageOptions.Links[Path.Combine(pub, "storage")] = storageRoot;
        StorageLinkCommand.Run(storageOptions);

        await using var app = TestApplication.Create(Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddStaticFiles(pub);
            s.AddStorage(o =>
            {
                o.AddPublic("public", v => v.Root = storageRoot);
                o.Links[Path.Combine(pub, "storage")] = storageRoot;
            });
        }));

        var ok = await app.GetAsync("/storage/covers/real.txt");
        ok.AssertOk();
        Assert.Equal("public cover", ok.Content);
        (await app.GetAsync("/storage/link.txt")).AssertStatus(404);
        (await app.GetAsync("/storage/linkdir/test")).AssertStatus(404);
        (await app.GetAsync("/elsewhere/test")).AssertStatus(404);
        var zipped = await app.GetAsync("/storage/covers/zipped.txt", [new("Accept-Encoding", "gzip")]);
        zipped.AssertOk();
        Assert.Equal("plain", zipped.Content);
        Assert.Null(zipped.Header("Content-Encoding"));
    }

    private sealed class FailingStream(long failAfter) : Stream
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
            if (_read >= failAfter)
                throw new IOException("synthetic source failure");
            var n = (int)Math.Min(buffer.Length, failAfter - _read);
            buffer[..n].Fill(0x41);
            _read += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A source that calls back halfway through, while the destination is partially written.</summary>
    private sealed class ObservingStream(long length, Action midway) : Stream
    {
        private long _read;
        private bool _called;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (!_called && _read >= length / 2)
            {
                _called = true;
                midway();
            }
            var n = (int)Math.Min(buffer.Length, length - _read);
            buffer[..n].Fill(0x42);
            _read += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
