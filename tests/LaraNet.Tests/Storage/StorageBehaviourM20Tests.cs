using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Validation;
using LaraNet.Storage;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Review findings 17, 27, 28, 29, 30, 31, 32 and 33 on the local driver, with the PHP 8.4 / Laravel v12.77.0 values
/// recorded by conformance/m20-laravel (hash() and Str::ascii outputs were produced by the locked vendor tree).
/// </summary>
public sealed class StorageBehaviourM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-behave-");

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows() && Directory.Exists(_root))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
                File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        StorageTestSupport.SafeDeleteDir(_root);
    }

    private LocalDisk Disk(bool throwOnError = false, Action<LocalDiskOptions>? configure = null, ILogger? logger = null)
    {
        var options = new LocalDiskOptions { Root = _root, Throw = throwOnError };
        configure?.Invoke(options);
        return new LocalDisk("local", options, logger: logger);
    }

    // Finding 17: append and prepend keep bytes exactly, with custom and empty separators.
    [Theory]
    [InlineData("|", true, new byte[] { 0xFF, 0x7C, 0x42 })]
    [InlineData("|", false, new byte[] { 0x42, 0x7C, 0xFF })]
    [InlineData("", true, new byte[] { 0xFF, 0x42 })]
    [InlineData("", false, new byte[] { 0x42, 0xFF })]
    [InlineData("\n", true, new byte[] { 0xFF, 0x0A, 0x42 })]
    public async Task Finding17_AppendAndPrepend_PreserveBytes(string separator, bool append, byte[] expected)
    {
        var disk = Disk();
        await disk.PutAsync("bin", new byte[] { 0xFF });
        Assert.True(append ? await disk.AppendAsync("bin", "B", separator) : await disk.PrependAsync("bin", "B", separator));
        Assert.Equal(expected, await disk.GetAsync("bin"));
    }

    // Finding 17: a read failure is not "missing", so the file is never overwritten with only the new data.
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Finding17_UnreadableFile_IsNotOverwritten()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            return;
        var disk = Disk();
        await disk.PutAsync("locked.txt", "precious");
        var path = Path.Combine(_root, "locked.txt");
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            Assert.False(await disk.PrependAsync("locked.txt", "new"));
        }
        finally
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Assert.Equal("precious", await File.ReadAllTextAsync(path));
        await Assert.ThrowsAnyAsync<StorageException>(async () =>
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
            try { await Disk(throwOnError: true).PrependAsync("locked.txt", "new"); }
            finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        });
    }

    // Finding 17: concurrent appends on one disk lose nothing.
    [Fact]
    public async Task Finding17_ConcurrentAppends_LoseNoUpdates()
    {
        var disk = Disk();
        await disk.PutAsync("log", "start");
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => disk.AppendAsync("log", "line" + i)));
        var lines = (await disk.GetStringAsync("log"))!.Split('\n');
        Assert.Equal(41, lines.Length);
        Assert.Equal(40, lines.Count(l => l.StartsWith("line", StringComparison.Ordinal)));
    }

    // Finding 27: the random stem is cached per file, the extension comes from the content, and Store reuses it.
    [Fact]
    public async Task Finding27_HashName_IsCachedPerFile_AndUsesTheContentExtension()
    {
        await using var app = TestApplication.Create(Application.Configure().WithServices(s => s.AddStorage(o => o.AddLocal("local", v => v.Root = _root))));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        var file = UploadedFileFake.CreateWithContent("misleading.png", "plain text");
        var name = file.HashName();
        Assert.Equal(name, file.HashName());
        Assert.EndsWith(".txt", name);
        Assert.Equal(44, name.Length);
        Assert.Equal("avatars/" + name, file.HashName("avatars/"));
        Assert.Equal(name, await file.StoreAsync(storage));
        Assert.Equal("dir/" + name, await storage.Disk().PutFileAsync("dir", file));
        Assert.Equal("avatar.png", await file.StoreAsAsync(storage, "avatar.png"));
        Assert.True(await storage.Disk().FileExistsAsync("avatar.png"));
        Assert.Equal("pub/x.png", await file.StorePubliclyAsAsync(storage, "pub", "x.png", options: new StorageWriteOptions { Headers = new Dictionary<string, string> { ["Cache-Control"] = "max-age=60" } }));
        Assert.Equal(StorageVisibility.Public, await storage.Disk().GetVisibilityAsync("pub/x.png"));
        Assert.Equal("viaput/" + name, await storage.Disk().PutAsync("viaput", file));
    }

    // Finding 27: the extension comes from the content as PHP's guessExtension sees it. Unrecognized binary is
    // application/octet-stream, whose first Symfony extension is "bin" (PHP 8.4 printed
    // 6LLq7BQxLJ7HbCSUJfhQmGUWa1yiLuawtHMtoRmb.bin for these bytes); an empty file (application/x-empty) has none.
    [Fact]
    public void Finding27_ExtensionComesFromContent_AsPhpGuessesIt()
    {
        var file = UploadedFileFake.CreateWithContent("blob.weird", new byte[] { 0x00, 0x01, 0x02, 0x03, 0xFE });
        Assert.EndsWith(".bin", file.HashName());
        Assert.Equal(44, file.HashName().Length);
        var name = ValidationFile.FromBytes("blob.weird", []).HashName();
        Assert.Equal(40, name.Length);
        Assert.All(name, c => Assert.True(char.IsAsciiLetterOrDigit(c)));
    }

    // Finding 28: a seekable stream is rewound before writing, as Flysystem does.
    [Fact]
    public async Task Finding28_SeekableStreams_AreRewound()
    {
        var disk = Disk();
        using var stream = new MemoryStream("hello"u8.ToArray()) { Position = 2 };
        Assert.True(await disk.PutAsync("resource", stream));
        Assert.Equal("hello", await disk.GetStringAsync("resource"));
        stream.Position = 3;
        Assert.True(await disk.WriteStreamAsync("resource2", stream));
        Assert.Equal("hello", await disk.GetStringAsync("resource2"));
    }

    // Finding 29: metadata of a missing file throws UnableToRetrieveMetadata whatever "throw" says.
    [Fact]
    public async Task Finding29_MissingMetadata_ThrowsEvenWhenSilent_MimeAndChecksumReturnNull()
    {
        var disk = Disk(throwOnError: false);
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.SizeAsync("missing"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.LastModifiedAsync("missing"));
        await Assert.ThrowsAnyAsync<StorageException>(() => disk.GetVisibilityAsync("missing"));
        Assert.Null(await disk.MimeTypeAsync("missing"));
        Assert.Null(await disk.ChecksumAsync("missing"));
        Assert.Null(await disk.GetAsync("missing"));
        var strict = Disk(throwOnError: true);
        await Assert.ThrowsAnyAsync<StorageException>(() => strict.MimeTypeAsync("missing"));
        await Assert.ThrowsAnyAsync<StorageException>(() => strict.ChecksumAsync("missing"));
        await Assert.ThrowsAnyAsync<StorageException>(() => strict.GetAsync("missing"));
    }

    // Finding 29: a missing read is reported when "report" is on.
    [Fact]
    public async Task Finding29_MissingRead_IsReported()
    {
        var logger = new CapturingLogger();
        var disk = Disk(configure: o => o.Report = true, logger: logger);
        Assert.Null(await disk.GetAsync("missing"));
        Assert.Contains(logger.Entries, e => e.Contains("missing", StringComparison.Ordinal));
    }

    // Finding 29: literal modes, configured directory modes and Flysystem's exact-match visibility mapping.
    [Fact]
    public async Task Finding29_LiteralModes_AndExactVisibilityMapping()
    {
        if (OperatingSystem.IsWindows())
            return;
        var disk = Disk();
        await disk.PutAsync("pub/file", "x", StorageWriteOptions.Public);
        Assert.Equal((UnixFileMode)Convert.ToInt32("644", 8), File.GetUnixFileMode(Path.Combine(_root, "pub", "file")));
        await disk.PutAsync("priv/file", "x");
        Assert.Equal((UnixFileMode)Convert.ToInt32("600", 8), File.GetUnixFileMode(Path.Combine(_root, "priv", "file")));
        Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(Path.Combine(_root, "priv")));
        Assert.True(await disk.MakeDirectoryAsync("opendir"));
        Assert.True(await disk.SetVisibilityAsync("opendir", StorageVisibility.Public));
        Assert.Equal((UnixFileMode)Convert.ToInt32("755", 8), File.GetUnixFileMode(Path.Combine(_root, "opendir")));
        Assert.Equal(StorageVisibility.Public, await disk.GetVisibilityAsync("opendir"));

        var custom = Disk(configure: o =>
        {
            o.Permissions.FilePublic = (UnixFileMode)Convert.ToInt32("640", 8);
            o.Permissions.FilePrivate = (UnixFileMode)Convert.ToInt32("604", 8);
            o.DirectoryVisibility = StorageVisibility.Public;
            o.Permissions.DirectoryPublic = (UnixFileMode)Convert.ToInt32("750", 8);
        });
        await custom.PutAsync("c/public", "x", StorageWriteOptions.Public);
        await custom.PutAsync("c/private", "x", StorageWriteOptions.Private);
        Assert.Equal((UnixFileMode)Convert.ToInt32("750", 8), File.GetUnixFileMode(Path.Combine(_root, "c")));
        Assert.Equal(StorageVisibility.Public, await custom.GetVisibilityAsync("c/public"));
        Assert.Equal(StorageVisibility.Private, await custom.GetVisibilityAsync("c/private"));
        File.SetUnixFileMode(Path.Combine(_root, "c", "private"), (UnixFileMode)Convert.ToInt32("400", 8));
        Assert.Equal(StorageVisibility.Public, await custom.GetVisibilityAsync("c/private"));
    }

    // Finding 30: checksums match PHP's hash() names and outputs.
    [Theory]
    [InlineData("md5", "5eb63bbbe01eeed093cb22bb8f5acdc3")]
    [InlineData("sha1", "2aae6c35c94fcfb415dbe95f408b9ce91ee846ed")]
    [InlineData("sha256", "b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9")]
    [InlineData("sha384", "fdbd8e75a67f29f701a4e040385e2e23986303ea10239211af907fcbb83578b3e417cb71ce646efd0819dd8c088de1bd")]
    [InlineData("sha512", "309ecc489c12d6eb4cc40f50c902f2b4d0ed77ee511a7c7a9bcd3ca86d4cd86f989dd35bc5ff499670da34255b45b0cfd830e81f605dcf7dc5542e93ae9cd76f")]
    [InlineData("crc32", "7813f744")]
    [InlineData("crc32b", "0d4a1185")]
    [InlineData("crc32c", "c99465aa")]
    [InlineData("xxh32", "cebb6622")]
    [InlineData("xxh64", "45ab6734b21e6968")]
    [InlineData("xxh3", "d447b1ea40e6988b")]
    [InlineData("xxh128", "df8d09e93f874900a99b8775cc15b6c7")]
    public async Task Finding30_Checksums_MatchPhpHash(string algorithm, string expected)
    {
        var disk = Disk();
        await disk.PutAsync("check", "hello world");
        Assert.Equal(expected, await disk.ChecksumAsync("check", algorithm));
    }

    [Fact]
    public async Task Finding30_DefaultIsMd5_AndUnknownAlgorithmsAreRefused()
    {
        var disk = Disk();
        await disk.PutAsync("check", "hello world");
        Assert.Equal("5eb63bbbe01eeed093cb22bb8f5acdc3", await disk.ChecksumAsync("check"));
        await Assert.ThrowsAsync<ArgumentException>(() => disk.ChecksumAsync("check", "whirlpool-ish"));
    }

    // Finding 31: dotfiles are listed and listings are sorted (a documented difference from backend order).
    [Fact]
    public async Task Finding31_Listings_IncludeDotfiles_AndAreSorted()
    {
        var disk = Disk();
        foreach (var name in new[] { "zz/file", "aa/file", ".hidden", "10", "9", "é" })
            await disk.PutAsync(name, "x");
        await disk.MakeDirectoryAsync("empty");
        Assert.Equal([".hidden", "10", "9", "é"], await disk.FilesAsync());
        Assert.Equal(["aa", "empty", "zz"], await disk.DirectoriesAsync());
    }

    // Finding 32: the ASCII fallback matches Str::ascii for the recorded names.
    [Theory]
    [InlineData("straße øß Æ.txt", "attachment; filename=\"strasse oss AE.txt\"; filename*=utf-8''stra%C3%9Fe%20%C3%B8%C3%9F%20%C3%86.txt")]
    [InlineData("naïve café.txt", "attachment; filename=\"naive cafe.txt\"; filename*=utf-8''na%C3%AFve%20caf%C3%A9.txt")]
    [InlineData("Łódź Œuvre þorn.txt", "attachment; filename=\"Lodz OEuvre thorn.txt\"; filename*=utf-8''%C5%81%C3%B3d%C5%BA%20%C5%92uvre%20%C3%BEorn.txt")]
    [InlineData("Привет.doc", "attachment; filename=Privet.doc; filename*=utf-8''%D0%9F%D1%80%D0%B8%D0%B2%D0%B5%D1%82.doc")]
    [InlineData("€uro™.txt", "attachment; filename=EURuro.txt; filename*=utf-8''%E2%82%ACuro%E2%84%A2.txt")]
    [InlineData("日本語.txt", "attachment; filename=.txt; filename*=utf-8''%E6%97%A5%E6%9C%AC%E8%AA%9E.txt")]
    public void Finding32_FallbackNames_MatchStrAscii(string name, string expected)
        => Assert.Equal(expected, ContentDispositionFormatter.Format("attachment", name));

    // Finding 33: traversal rejection does not depend on Unicode normalization being available.
    [Theory]
    [InlineData("．．/x")]
    [InlineData("‥/x")]
    [InlineData("a/﹒﹒/x")]
    [InlineData("a/․․")]
    [InlineData("a／b")]
    [InlineData("a＼b")]
    [InlineData("a﹨b")]
    public void Finding33_CompatibilityDotsAndSlashes_AreRejectedWithoutNormalization(string path)
        => Assert.Throws<StoragePathTraversalException>(() => PathNormalizer.Normalize(path));

    // Finding 33: the table above covers every BMP character whose NFKC form contains a dot or a slash.
    [Fact]
    public void Finding33_CompatibilityTable_CoversEveryNfkcDotAndSlash()
    {
        var missing = new List<string>();
        for (var c = 0x80; c <= 0xFFFF; c++)
        {
            if (c is >= 0xD800 and <= 0xDFFF)
                continue;
            var text = ((char)c).ToString();
            string nfkc;
            try { nfkc = text.Normalize(NormalizationForm.FormKC); }
            catch (ArgumentException) { continue; }
            if (nfkc.IndexOfAny(['.', '/', '\\']) < 0)
                continue;
            if (!PathNormalizer.IsCompatibilitySeparatorOrDot((char)c))
                missing.Add($"U+{c:X4} -> {nfkc}");
        }
        Assert.Empty(missing);
    }

    // Finding 33: NFC and NFD are kept as given (Flysystem does not normalize), in every globalization mode.
    [Fact]
    public async Task Finding33_UnicodeForms_AreKeptAsGiven()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var disk = Disk();
        await disk.PutAsync("café.txt", "composed");
        await disk.PutAsync("café.txt", "decomposed");
        Assert.Equal("composed", await disk.GetStringAsync("café.txt"));
        Assert.Equal("decomposed", await disk.GetStringAsync("café.txt"));
        Assert.Equal("attachment; filename=cafe.txt; filename*=utf-8''caf%C3%A9.txt", ContentDispositionFormatter.Format("attachment", "café.txt"));
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception) + " " + exception?.Message);
    }
}
