using LaraNet.Core.IO;
using LaraNet.Storage;
using Xunit;

namespace LaraNet.Tests.Storage;

[CollectionDefinition("SecureRootWalk", DisableParallelization = true)]
public sealed class SecureRootWalkCollection;

/// <summary>
/// Blockers 1–4: the containment primitive itself, on both Linux paths: openat2 with RESOLVE_BENEATH and
/// RESOLVE_NO_SYMLINKS, and the component-by-component openat walk with O_NOFOLLOW used where openat2 is missing
/// (older kernels, seccomp filters) and on macOS. Runs alone because the walk is forced with a process-wide switch.
/// </summary>
[Collection("SecureRootWalk")]
public sealed class SecureRootM20Tests : IDisposable
{
    private readonly string _dir = StorageTestSupport.CreateTempDir("m20-secure-");
    private string Root => Path.Combine(_dir, "root");
    private string Outside => Path.Combine(_dir, "outside");

    public SecureRootM20Tests()
    {
        Directory.CreateDirectory(Path.Combine(Root, "real"));
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(Root, "real", "inside.txt"), "inside");
        File.CreateSymbolicLink(Path.Combine(Root, "file-link"), Path.Combine(Outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(Root, "dir-link"), Outside);
        Directory.CreateSymbolicLink(Path.Combine(Root, "real", "nested-link"), Outside);
        // A relative link that stays inside the root: RESOLVE_BENEATH alone would follow it, only NO_SYMLINKS refuses.
        Directory.CreateSymbolicLink(Path.Combine(Root, "alias"), "real");
    }

    public void Dispose()
    {
        SecureRoot.DisableOpenat2 = false;
        StorageTestSupport.SafeDeleteDir(_dir);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinksAreNeverFollowed_OnEitherResolutionPath(bool walk)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;
        SecureRoot.DisableOpenat2 = walk;
        using var root = SecureRoot.Open(Root);

        using (var inside = root.OpenFile("real/inside.txt"))
            Assert.Equal(6, inside.Info.Length);
        Assert.Equal(SecureEntryKind.Link, root.Stat("file-link").Kind);
        Assert.Equal(SecureEntryKind.Link, root.Stat("dir-link").Kind);

        foreach (var path in new[] { "file-link", "dir-link/secret.txt", "real/nested-link/secret.txt", "alias/inside.txt" })
            Assert.ThrowsAny<IOException>(() => root.OpenFile(path).Dispose());
        Assert.ThrowsAny<IOException>(() => root.OpenDirectory("dir-link", create: false, UnixFileMode.UserRead).Dispose());
        Assert.ThrowsAny<IOException>(() => root.DeleteFile("file-link"));
        await Assert.ThrowsAnyAsync<IOException>(() => root.WriteAtomicAsync("dir-link/new.txt", static (s, ct) => s.WriteAsync("x"u8.ToArray(), ct).AsTask(),
            UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, CancellationToken.None));
        await Assert.ThrowsAnyAsync<IOException>(() => root.WriteAtomicAsync("file-link", static (s, ct) => s.WriteAsync("x"u8.ToArray(), ct).AsTask(),
            UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, CancellationToken.None));

        Assert.Equal("secret", File.ReadAllText(Path.Combine(Outside, "secret.txt")));
        Assert.False(File.Exists(Path.Combine(Outside, "new.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheDiskFailsClosed_OnEitherResolutionPath(bool walk)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;
        SecureRoot.DisableOpenat2 = walk;
        using var disk = new LocalDisk("local", new LocalDiskOptions { Root = Root });
        Assert.Equal("inside", await disk.GetStringAsync("real/inside.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync("file-link"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync("dir-link/secret.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync("real/nested-link/secret.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.PutAsync("real/nested-link/x.txt", "x"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.GetAsync("alias/inside.txt"));
        await Assert.ThrowsAsync<StoragePathTraversalException>(() => disk.PutAsync("alias/x.txt", "x"));
        Assert.False(File.Exists(Path.Combine(Root, "real", "x.txt")));
        Assert.Equal(["real/inside.txt"], await disk.AllFilesAsync());
        Assert.Equal(["real"], await disk.AllDirectoriesAsync());
    }

    [Fact]
    public void Openat2_IsAvailableHere_SoBothPathsAreExercised()
    {
        if (!OperatingSystem.IsLinux())
            return;
        // If this kernel lacked openat2 (or seccomp blocked it) the "false" cases above would test the walk twice.
        using var root = SecureRoot.Open(Root);
        root.OpenFile("real/inside.txt").Dispose();
        Assert.True(SecureRoot.IsNative);
        Assert.True(SecureRoot.Native.Openat2Usable);
    }
}
