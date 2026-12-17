using System.Globalization;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Web;
using LaraNet.Storage;
using LaraNet.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Follow-up review of the signed URL format without <c>disk=</c> (finding 1): only a disk registered as served in
/// AddStorage, with the options instance it was registered with, signs storage URLs, and always under the prefix
/// frozen there. Probes S1, S2, S3 and S5 served another disk's file before this fix; S4 pins how URLs issued before
/// the upgrade (which still carry <c>disk=</c>) are served.
/// </summary>
public sealed class StorageServeRegistrationM20Tests : IDisposable
{
    private readonly string _dir = StorageTestSupport.CreateTempDir("m20-serve-reg-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_dir);

    private ApplicationBuilder Builder(Action<StorageOptions>? more = null)
        => Application.Configure().WithServices(s =>
        {
            s.AddWeb();
            s.AddSingleton(new AppKey(StorageServingM20Tests.Key, []));
            s.AddSignedUrls("http://localhost");
            s.AddStorage(o =>
            {
                o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; });
                o.AddLocal("two", v => { v.Root = Path.Combine(_dir, "two"); v.Serve = true; v.ServeRoutePrefix = "/files-two"; });
                more?.Invoke(o);
            });
        });

    private static string Relative(string url) => new Uri(url).PathAndQuery;

    private static string Future(TestApplication app)
        => app.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    // S1: Laravel's config([...]) then Storage::disk(): a disk added to the options after AddStorage is not served.
    [Fact]
    public async Task S1_DiskAddedAfterAddStorage_CannotSignStorageUrls()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("invoice.pdf", "LOCAL-SECRET");
        app.Services.GetRequiredService<StorageOptions>()
            .AddLocal("tenant", v => { v.Root = Path.Combine(_dir, "tenant"); v.Serve = true; });
        var tenant = storage.Disk("tenant");
        await tenant.PutAsync("invoice.pdf", "TENANT");

        Assert.False(tenant.ProvidesTemporaryUrls);
        var error = Assert.Throws<NotSupportedException>(() => tenant.TemporaryUrl("invoice.pdf", app.Clock.GetUtcNow().AddMinutes(5)));
        Assert.Contains("[tenant]", error.Message, StringComparison.Ordinal);
        Assert.Contains("AddStorage", error.Message, StringComparison.Ordinal);
    }

    // S1, second form: options replaced under a registered name after startup. The rebuilt disk is not the registered
    // one: it cannot sign, and the registered prefix no longer serves it.
    [Fact]
    public async Task S1_OptionsReplacedAfterAddStorage_CannotSignOrBeServed()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("k", "LOCAL");
        var genuine = Relative(storage.Disk("local").TemporaryUrl("k", app.Clock.GetUtcNow().AddMinutes(5)));
        Assert.Equal(200, (await app.GetAsync(genuine)).StatusCode);

        app.Services.GetRequiredService<StorageOptions>()
            .AddLocal("local", v => { v.Root = Path.Combine(_dir, "elsewhere"); v.Serve = true; });
        storage.ForgetDisk("local");
        var replaced = storage.Disk("local");
        await replaced.PutAsync("k", "ELSEWHERE");

        Assert.Throws<NotSupportedException>(() => replaced.TemporaryUrl("k", app.Clock.GetUtcNow().AddMinutes(5)));
        var response = await app.GetAsync(genuine);
        Assert.Equal(404, response.StatusCode);
        Assert.DoesNotContain("ELSEWHERE", response.Content, StringComparison.Ordinal);
    }

    // S2: the public LocalDisk constructor does not register a served disk.
    [Fact]
    public async Task S2_DiskBuiltWithTheConstructor_CannotSignStorageUrls()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("report.txt", "LOCAL-SECRET");
        using var adhoc = new LocalDisk("adhoc", new LocalDiskOptions { Root = Path.Combine(_dir, "adhoc"), Serve = true },
            app.Services.GetRequiredService<UrlSigner>(), time: app.Clock);
        await adhoc.PutAsync("report.txt", "ADHOC");

        Assert.False(adhoc.ProvidesTemporaryUrls);
        Assert.Throws<NotSupportedException>(() => adhoc.TemporaryUrl("report.txt", app.Clock.GetUtcNow().AddMinutes(5)));

        // A callback still works, as it does for a disk without Serve.
        adhoc.BuildTemporaryUrlsUsing((path, _, _) => "https://cdn.example/" + path);
        Assert.True(adhoc.ProvidesTemporaryUrls);
        Assert.Equal("https://cdn.example/report.txt", adhoc.TemporaryUrl("report.txt", app.Clock.GetUtcNow().AddMinutes(5)));
    }

    // S2, second form: a disk passed to Set() over a served name neither signs nor answers for the registered prefix.
    [Fact]
    public async Task S2_DiskSetOverAServedName_IsNotServedUnderItsPrefix()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("k", "LOCAL");
        var genuine = Relative(storage.Disk("local").TemporaryUrl("k", app.Clock.GetUtcNow().AddMinutes(5)));

        using var other = new LocalDisk("local", new LocalDiskOptions { Root = Path.Combine(_dir, "other"), Serve = true },
            app.Services.GetRequiredService<UrlSigner>(), time: app.Clock);
        await other.PutAsync("k", "OTHER");
        storage.Set("local", other);

        Assert.Throws<NotSupportedException>(() => storage.Disk("local").TemporaryUrl("k", app.Clock.GetUtcNow().AddMinutes(5)));
        var response = await app.GetAsync(genuine);
        Assert.Equal(404, response.StatusCode);
        Assert.DoesNotContain("OTHER", response.Content, StringComparison.Ordinal);
    }

    // S3: Storage::extend: a custom driver that returns a served LocalDisk is not registered.
    [Fact]
    public async Task S3_CustomDriverReturningAServedLocalDisk_CannotSignStorageUrls()
    {
        await using var app = TestApplication.Create(Builder(o =>
        {
            o.Extend("tenantfs", (sp, cfg) => new LocalDisk("tenantfs",
                new LocalDiskOptions { Root = Path.Combine(_dir, "custom"), Serve = true }, sp.GetRequiredService<UrlSigner>(), time: sp.GetService<TimeProvider>()));
            o.AddDisk("custom", new CustomDiskOptions("tenantfs"));
        }));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("a.txt", "LOCAL-SECRET");
        await storage.Disk("custom").PutAsync("a.txt", "CUSTOM");

        Assert.False(storage.Disk("custom").ProvidesTemporaryUrls);
        Assert.Throws<NotSupportedException>(() => storage.Disk("custom").TemporaryUrl("a.txt", app.Clock.GetUtcNow().AddMinutes(5)));
    }

    // S5: a served disk's options are live objects; a ServeRoutePrefix changed after startup does not move its URLs
    // under another disk's prefix. The disk keeps signing under the prefix frozen at AddStorage, which serves it.
    [Fact]
    public async Task S5_ServeRoutePrefixChangedAfterStartup_DoesNotMoveSignedUrls()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("k", "LOCAL-SECRET");
        await storage.Disk("two").PutAsync("k", "TWO");
        ((LocalDiskOptions)app.Services.GetRequiredService<StorageOptions>().Disks["two"]).ServeRoutePrefix = "/storage";

        var url = Relative(storage.Disk("two").TemporaryUrl("k", app.Clock.GetUtcNow().AddMinutes(5)));
        Assert.StartsWith("/files-two/k?", url, StringComparison.Ordinal);
        var response = await app.GetAsync(url);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal("TWO", response.Content);
    }

    // S4: URLs issued before the upgrade carry a signed disk= parameter. They stay valid until they expire and are
    // served by the disk that owns the prefix, whatever disk= names (it is covered by the signature, never routed on).
    [Fact]
    public async Task S4_UrlsIssuedBeforeTheUpgrade_AreServedByThePrefixOwner()
    {
        await using var app = TestApplication.Create(Builder());
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("local").PutAsync("x", "LOCAL");
        await storage.Disk("two").PutAsync("x", "TWO");
        var future = Future(app);
        foreach (var query in new[] { $"disk=local&expires={future}", $"disk=two&expires={future}", $"disk=nope&disk=two&expires={future}" })
        {
            var response = await app.GetAsync(StorageServingM20Tests.HandSign($"/storage/x?{query}"));
            Assert.Equal(200, response.StatusCode);
            Assert.Equal("LOCAL", response.Content);
        }
        var underTwo = await app.GetAsync(StorageServingM20Tests.HandSign($"/files-two/x?disk=local&expires={future}"));
        Assert.Equal(200, underTwo.StatusCode);
        Assert.Equal("TWO", underTwo.Content);

        // disk= is part of the signed URL: changing it breaks the signature.
        var signed = StorageServingM20Tests.HandSign($"/storage/x?disk=local&expires={future}");
        Assert.Equal(403, (await app.GetAsync(signed.Replace("disk=local", "disk=two", StringComparison.Ordinal))).StatusCode);
    }

    // Scoped disks and disks with their own Prefix sign as the registered disk, so they keep working.
    [Fact]
    public async Task ScopedAndPrefixedRegisteredDisks_StillSign()
    {
        await using var app = TestApplication.Create(Builder(o =>
        {
            o.AddScoped("tenant", "local", "tenant-a");
            o.AddLocal("prefixed", v => { v.Root = Path.Combine(_dir, "prefixed"); v.Serve = true; v.ServeRoutePrefix = "/p"; v.Prefix = "inner"; });
        }));
        var storage = app.Services.GetRequiredService<IStorageManager>();
        await storage.Disk("tenant").PutAsync("doc.txt", "TENANT");
        await storage.Disk("prefixed").PutAsync("doc.txt", "PREFIXED");

        var tenant = await app.GetAsync(Relative(storage.Disk("tenant").TemporaryUrl("doc.txt", app.Clock.GetUtcNow().AddMinutes(5))));
        Assert.Equal("TENANT", tenant.Content);
        var prefixed = await app.GetAsync(Relative(storage.Disk("prefixed").TemporaryUrl("doc.txt", app.Clock.GetUtcNow().AddMinutes(5))));
        Assert.Equal("PREFIXED", prefixed.Content);
    }

    // a21396d: PrefixFor now runs only in AddStorage; its results and errors stay those of the string implementation
    // on the review's 22 inputs.
    public static TheoryData<string?, string?> PrefixInputs() => new()
    {
        { "//x", null }, { "x/", null }, { "/x/", null }, { "/a//b", null }, { "/./a", null }, { "/..", null }, { "/", null }, { "", null },
        { "/storage", null }, { "storage", null }, { "/a/b/c", null }, { "/a/.", null }, { "/a b", null }, { "/aé", null }, { "///a///", null },
        { null, "/storage" }, { null, "https://cdn.example/media/" }, { null, "http://x.example/a//b" }, { null, "http://x.example/" },
        { null, "storage/" }, { null, "ftp://x.example/media" }, { null, "http://x.example/a/%2e/b" },
    };

    [Theory]
    [MemberData(nameof(PrefixInputs))]
    public void PrefixFor_MatchesTheStringImplementation(string? serveRoutePrefix, string? url)
    {
        var options = new LocalDiskOptions { ServeRoutePrefix = serveRoutePrefix, Url = url, Serve = true };
        Assert.Equal(Describe(ReferencePrefixFor, options), Describe(StorageServing.PrefixFor, options));
    }

    private static string Describe(Func<string, LocalDiskOptions, string> prefixFor, LocalDiskOptions options)
    {
        try
        {
            return "ok " + prefixFor("d", options);
        }
        catch (Exception error)
        {
            return error.GetType().Name + " " + error.Message;
        }
    }

    /// <summary>The 50d9f14 implementation, before the span rewrite.</summary>
    private static string ReferencePrefixFor(string disk, LocalDiskOptions options)
    {
        var prefix = options.ServeRoutePrefix;
        if (string.IsNullOrEmpty(prefix) && !string.IsNullOrEmpty(options.Url))
            prefix = Uri.TryCreate(options.Url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https"
                ? absolute.AbsolutePath
                : options.Url;
        if (string.IsNullOrEmpty(prefix))
            prefix = "/storage";
        var trimmed = prefix.Trim('/');
        if (trimmed.Length == 0)
            throw new InvalidOperationException($"Storage disk [{disk}] cannot be served at the site root; set ServeRoutePrefix.");
        foreach (var segment in trimmed.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                throw new InvalidOperationException($"Storage disk [{disk}] serve prefix '{prefix}' may not contain empty, '.' or '..' segments.");
        }
        prefix = "/" + trimmed;
        foreach (var c in prefix)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~'))
                throw new InvalidOperationException($"Storage disk [{disk}] serve prefix '{prefix}' may contain only letters, digits, '-', '_', '.', '~' and '/'.");
        }
        return prefix;
    }

    // Recheck R4: a second AddStorage call would leave the first call's handler serving prefixes the live options no
    // longer know (a 500). It is refused, with a message that says what to do.
    [Fact]
    public void R4_ASecondAddStorageCall_Throws()
    {
        var services = new ServiceCollection();
        services.AddStorage(o => o.AddLocal("local", v => { v.Root = Path.Combine(_dir, "root"); v.Serve = true; }));
        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddStorage(o => o.AddLocal("two", v => { v.Root = Path.Combine(_dir, "two"); v.Serve = true; v.ServeRoutePrefix = "/files-two"; })));
        Assert.Contains("already called", error.Message, StringComparison.Ordinal);
    }
}
