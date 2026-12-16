extern alias Sample;

using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Generated;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Storage;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using StorageFake = LaraNet.Testing.Fakes.Storage;

namespace LaraNet.Tests.Storage;

public sealed record AvatarUploadRequest(string Label, IFormFile Avatar) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["label"] = "required|string|max:50",
        ["avatar"] = "required|file|image|dimensions:width=20,height=10",
    };
}

public sealed class AvatarUploadController
{
    [Post("/upload-avatar")]
    public async Task<Response> Store([FromBody] AvatarUploadRequest payload, Request request)
    {
        var storage = request.Services.GetRequiredService<IStorageManager>();
        var path = await payload.Avatar.StorePubliclyAsync(storage, "avatars", disk: "public", ct: request.Aborted);
        return Response.Text($"{payload.Label}:{path}", 201);
    }
}

internal sealed class InvoiceMailable(string storagePath, string? disk = null) : Mailable
{
    public override Envelope Envelope() => new() { Subject = "Your Invoice" };

    public override Content Content() => new() { HtmlString = "<p>See attached invoice.</p>" };

    public override IEnumerable<Attachment> Attachments()
        => disk is null
            ? [Attachment.FromStorage(storagePath).As("invoice.pdf")]
            : [Attachment.FromStorageDisk(disk, storagePath).As("invoice.pdf")];
}

internal sealed class FluentStorageMailable(string path, string? disk) : Mailable
{
    public override void Build()
    {
        Subject("Fluent Storage Attachment").Html("<p>Attached</p>");
        if (disk is null)
            AttachFromStorage(path, "doc.txt", "text/plain");
        else
            AttachFromStorageDisk(disk, path, "doc.txt", "text/plain");
    }
}

public sealed class StorageIntegrationM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-int-");

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    [Fact]
    public async Task FormRequest_WithIFormFile_BindsAndValidatesWithM15Rules()
    {
        var builder = Application.Configure()
            .WithServices(s =>
            {
                s.AddTransient<AvatarUploadController>();
                s.AddStorage(st => st.AddPublic("public", o => o.Root = _root));
            })
            .WithRoutes(r => r.Map(router => router.Post("/upload-avatar", GeneratedDispatchers.AvatarUploadController_Store)));

        await using var app = TestApplication.Create(builder);
        using var fake = StorageFake.Fake(app, "public");

        // 1. Valid 20x10 PNG image -> 201 and stored on fake public disk
        var validPng = UploadedFileFake.Image("me.png", 20, 10).ToTestFile("avatar");
        var ok = await app.PostMultipartAsync("/upload-avatar",
            new Dictionary<string, string> { ["label"] = "Profile" },
            [validPng]);
        ok.AssertStatus(201);
        Assert.StartsWith("Profile:avatars/", ok.Content);
        var storedPath = ok.Content["Profile:".Length..];
        fake.AssertExists(storedPath);
        fake.AssertCount("avatars", 1);

        // 2. Wrong dimensions (30x30 instead of 20x10) -> 422
        var wrongDim = UploadedFileFake.Image("big.png", 30, 30).ToTestFile("avatar");
        var badDim = await app.PostMultipartAsync("/upload-avatar",
            new Dictionary<string, string> { ["label"] = "Profile" },
            [wrongDim]);
        badDim.AssertStatus(422);

        // 3. Non-image text file -> 422
        var notImage = UploadedFileFake.CreateWithContent("evil.txt", "hello").ToTestFile("avatar");
        var badMime = await app.PostMultipartAsync("/upload-avatar",
            new Dictionary<string, string> { ["label"] = "Profile" },
            [notImage]);
        badMime.AssertStatus(422);

        // 4. Missing file -> 422
        var missing = await app.PostMultipartAsync("/upload-avatar",
            new Dictionary<string, string> { ["label"] = "Profile" },
            []);
        missing.AssertStatus(422);
    }

    [Fact]
    public void StorageLinkCommand_Creates_Relative_ForceReplaces_And_Unlinks()
    {
        var target = Path.Combine(_root, "storage", "app", "public");
        var link = Path.Combine(_root, "public", "storage");
        var opts = new StorageOptions();
        opts.Links[link] = target;

        // Create
        var r1 = StorageLinkCommand.Run(opts);
        Assert.Single(r1);
        Assert.True(r1[0].Created);
        Assert.True(Directory.Exists(link));

        // Second run without --force skips
        var r2 = StorageLinkCommand.Run(opts);
        Assert.False(r2[0].Created);

        // With --force --relative replaces with relative symlink
        var r3 = StorageLinkCommand.Run(opts, relative: true, force: true);
        Assert.True(r3[0].Created);
        Assert.True(r3[0].Replaced);
        Assert.False(Path.IsPathRooted(new DirectoryInfo(link).LinkTarget!));

        // Unlink removes it
        var r4 = StorageLinkCommand.Unlink(opts);
        Assert.True(r4[0].Replaced);
        Assert.False(Directory.Exists(link));

        // CLI helper
        using var sw = new StringWriter();
        Assert.True(StorageLinkCommand.TryRunCli(["storage:link", "--relative"], opts, sw));
        Assert.Contains("has been connected", sw.ToString());
        Assert.True(StorageLinkCommand.TryRunCli(["storage:unlink"], opts, sw));
        Assert.Contains("has been deleted", sw.ToString());
    }

    [Fact]
    public async Task MailIntegration_AttachFromStorage_And_AttachmentFromStorageDisk()
    {
        var dirA = Path.Combine(_root, "default");
        var dirB = Path.Combine(_root, "invoices");
        var services = new ServiceCollection();
        services.AddStorage(s =>
        {
            s.Default = "local";
            s.AddLocal("local", o => o.Root = dirA);
            s.AddLocal("invoices", o => o.Root = dirB);
        });
        services.AddMail(m =>
        {
            m.Default = "array";
            m.AddArray("array");
            m.From = new Address("noreply@example.com", "LaraNet");
        });

        using var sp = services.BuildServiceProvider();
        var storage = sp.GetRequiredService<IStorageManager>();
        var mail = sp.GetRequiredService<IMailManager>();
        var array = (ArrayTransport)mail.Mailer("array").Transport;

        await storage.PutAsync("reports/q1.pdf", "%PDF-1.4\nQ1");
        await storage.Disk("invoices").PutAsync("2026/inv-42.pdf", "%PDF-1.4\nINV42");

        // 1. Attachment.FromStorage (default disk)
        var m1 = new InvoiceMailable("reports/q1.pdf");
        // Attachments() objects are checked with HasAttachment(Attachment); HasAttachmentFromStorage covers only the
        // fluent AttachFromStorage list, as Laravel's diskAttachments (review finding 37).
        Assert.True(m1.HasAttachment(Attachment.FromStorage("reports/q1.pdf").As("invoice.pdf")));
        Assert.False(m1.HasAttachment(Attachment.FromStorage("reports/q1.pdf")));
        Assert.False(m1.HasAttachmentFromStorage("reports/q1.pdf"));
        await mail.To("alice@example.com").SendNowAsync(m1);

        // 2. Attachment.FromStorageDisk (named disk)
        var m2 = new InvoiceMailable("2026/inv-42.pdf", "invoices");
        Assert.True(m2.HasAttachment(Attachment.FromStorageDisk("invoices", "2026/inv-42.pdf").As("invoice.pdf")));
        Assert.False(m2.HasAttachment(Attachment.FromStorageDisk(null, "2026/inv-42.pdf").As("invoice.pdf")));
        await mail.To("bob@example.com").SendNowAsync(m2);

        // 3. Fluent Build() AttachFromStorageDisk
        var m3 = new FluentStorageMailable("2026/inv-42.pdf", "invoices");
        await mail.To("carol@example.com").SendNowAsync(m3);

        Assert.Equal(3, array.Messages.Count);
        Assert.Equal("invoice.pdf", array.Messages[0].Original.Parts[0].FileName);
        Assert.Equal("%PDF-1.4\nQ1", Encoding.UTF8.GetString(array.Messages[0].Original.Parts[0].Body.Span));
        Assert.Equal("application/pdf", array.Messages[0].Original.Parts[0].ContentType);

        Assert.Equal("%PDF-1.4\nINV42", Encoding.UTF8.GetString(array.Messages[1].Original.Parts[0].Body.Span));
        Assert.Equal("doc.txt", array.Messages[2].Original.Parts[0].FileName);
        Assert.Equal("text/plain", array.Messages[2].Original.Parts[0].ContentType);
    }

    [Fact]
    public async Task StorageFake_And_PersistentFake_AssertionsAndCleanup()
    {
        var builder = Application.Configure()
            .WithServices(s => s.AddStorage(st => st.AddLocal("local", o => o.Root = _root)));
        await using var app = TestApplication.Create(builder);

        string fakeRoot;
        using (var fake = StorageFake.Fake(app, "local"))
        {
            fakeRoot = fake.Root;
            fake.AssertDirectoryEmpty("");
            fake.AssertMissing("nope.txt");

            await app.Services.GetRequiredService<IStorageManager>().PutAsync("dir/a.txt", "alpha");
            await fake.PutAsync("dir/b.txt", "beta");

            fake.AssertExists("dir/a.txt", "alpha");
            fake.AssertExists(["dir/a.txt", "dir/b.txt"]);
            fake.AssertCount("dir", 2);

            // Failing probes throw AssertionFailedException
            Assert.Throws<AssertionFailedException>(() => fake.AssertExists("missing.txt"));
            Assert.Throws<AssertionFailedException>(() => fake.AssertExists("dir/a.txt", "wrong"));
            Assert.Throws<AssertionFailedException>(() => fake.AssertMissing("dir/a.txt"));
            Assert.Throws<AssertionFailedException>(() => fake.AssertCount("dir", 99));
            Assert.Throws<AssertionFailedException>(() => fake.AssertDirectoryEmpty("dir"));
        }

        // Non-persistent fake cleans up its temp root on dispose
        Assert.False(Directory.Exists(fakeRoot));

        // PersistentFake preserves files across calls
        var persistentName = "persist-" + Guid.NewGuid().ToString("N")[..8];
        string persistentRoot;
        using (var p1 = StorageFake.PersistentFake(app, persistentName))
        {
            persistentRoot = p1.Root;
            await p1.PutAsync("kept.txt", "still-here");
        }
        try
        {
            using var p2 = StorageFake.PersistentFake(app, persistentName);
            p2.AssertExists("kept.txt", "still-here");
        }
        finally
        {
            StorageTestSupport.SafeDeleteDir(persistentRoot);
        }
    }
}
