using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

/// <summary>A queued mailable whose storage attachments are added with the fluent methods before dispatch.</summary>
public sealed class QueuedStorageMail : Mailable, IShouldQueue
{
}

/// <summary>
/// Review findings 7 and 37: a queued fluent storage attachment travels as a versioned storage reference (kind, disk,
/// path) and is read through the disk on the worker; old payloads fail clearly; storage assertions compare exactly.
/// Every case goes through the real sync queue, which serializes the job to its JSON payload and runs it from there.
/// </summary>
public sealed class StorageMailQueueM20Tests : IDisposable
{
    private readonly string _root = StorageTestSupport.CreateTempDir("m20-mailq-");
    private readonly string _cwd;

    public StorageMailQueueM20Tests()
    {
        _cwd = Path.Combine(_root, "cwd");
        Directory.CreateDirectory(_cwd);
    }

    public void Dispose() => StorageTestSupport.SafeDeleteDir(_root);

    private ServiceProvider Services() => new ServiceCollection()
        .AddStorage(s =>
        {
            s.AddLocal("local", o => o.Root = Path.Combine(_root, "local"));
            s.AddLocal("two", o => o.Root = Path.Combine(_root, "two"));
        })
        .AddMail(m =>
        {
            m.Default = "array";
            m.AddArray("array");
            m.From = new Address("noreply@example.com", "LaraNet");
        })
        .AddQueue(q => q.AddSync())
        .BuildServiceProvider();

    private static ArrayTransport Array(IServiceProvider services)
        => (ArrayTransport)services.GetRequiredService<IMailManager>().Mailer("array").Transport;

    private static async Task SendQueuedAsync(IServiceProvider services, Mailable mailable)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMailManager>().To("ana@example.com").SendAsync(mailable);
    }

    private static string Payload(IServiceProvider services, Mailable mailable)
    {
        var queue = (QueueBase)services.GetRequiredService<QueueManager>().Connection("sync");
        return queue.CreatePayload(new SendQueuedMailable(mailable.To("ana@example.com")), "default");
    }

    // Finding 7: the worker reads the disk, never a same-named file in its working directory.
    [Fact]
    public async Task Finding07_QueuedStorageAttachment_IsReadFromTheDisk_OnTheWorker()
    {
        using var services = Services();
        var storage = services.GetRequiredService<IStorageManager>();
        await storage.Disk("two").PutAsync("path", "disk-bytes");
        await File.WriteAllTextAsync(Path.Combine(_cwd, "path"), "cwd-copy");
        var previous = Environment.CurrentDirectory;
        Environment.CurrentDirectory = _cwd;
        try
        {
            var mail = new QueuedStorageMail();
            mail.Subject("Queued").Html("<p>x</p>").AttachFromStorageDisk("two", "path", "report.txt", "text/plain");
            await SendQueuedAsync(services, mail);
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
        var part = Assert.Single(Assert.Single(Array(services).Messages).Original.Parts);
        Assert.Equal("disk-bytes", Encoding.UTF8.GetString(part.Body.Span));
        Assert.Equal("report.txt", part.FileName);
        Assert.Equal("text/plain", part.ContentType);
    }

    // Finding 7: the payload carries a versioned kind, the disk and the path.
    [Fact]
    public void Finding07_Payload_IsAVersionedStorageReference()
    {
        using var services = Services();
        var mail = new QueuedStorageMail();
        mail.Subject("Queued").Html("<p>x</p>").AttachFromStorageDisk("two", "dir/a.pdf").AttachFromStorage("b.txt");
        var payload = JsonNode.Parse(Payload(services, mail))!;
        var attachments = payload["data"]!["command"]!["attachments"]!.AsArray();
        Assert.Equal("storage", (string)attachments[0]!["kind"]!);
        Assert.Equal(1, (int)attachments[0]!["v"]!);
        Assert.Equal("two", (string)attachments[0]!["disk"]!);
        Assert.Equal("dir/a.pdf", (string)attachments[0]!["path"]!);
        Assert.Equal("storage", (string)attachments[1]!["kind"]!);
        Assert.Null(attachments[1]!["disk"]);
    }

    // Finding 7: bytes replaced after dispatch are the bytes sent; a file deleted after dispatch fails the job.
    [Fact]
    public async Task Finding07_ReplacedBytesAreSent_AndAMissingFileFailsTheJob()
    {
        using var services = Services();
        var storage = services.GetRequiredService<IStorageManager>();
        await storage.Disk("two").PutAsync("doc.txt", "first");
        var mail = new QueuedStorageMail();
        mail.Subject("Queued").Html("<p>x</p>").AttachFromStorageDisk("two", "doc.txt");
        var payload = Payload(services, mail);
        await storage.Disk("two").PutAsync("doc.txt", "replaced");
        var queue = services.GetRequiredService<QueueManager>().Connection("sync");
        await queue.PushRawAsync(payload);
        Assert.Equal("replaced", Encoding.UTF8.GetString(Assert.Single(Array(services).Messages).Original.Parts[0].Body.Span));

        await storage.Disk("two").DeleteAsync("doc.txt");
        var error = await Assert.ThrowsAnyAsync<Exception>(async () => await queue.PushRawAsync(payload));
        Assert.Contains("doc.txt", error.ToString());
        Assert.Single(Array(services).Messages);
    }

    // Finding 7: a path the disk refuses stays refused on the worker.
    [Fact]
    public async Task Finding07_PathRejectedByTheDisk_FailsTheJob()
    {
        using var services = Services();
        var mail = new QueuedStorageMail();
        mail.Subject("Queued").Html("<p>x</p>").AttachFromStorageDisk("two", "doc.txt");
        var payload = JsonNode.Parse(Payload(services, mail))!;
        payload["data"]!["command"]!["attachments"]![0]!["path"] = "../local/secret.txt";
        await File.WriteAllTextAsync(Path.Combine(_root, "secret.txt"), "secret");
        var queue = services.GetRequiredService<QueueManager>().Connection("sync");
        await Assert.ThrowsAnyAsync<StorageException>(async () => await queue.PushRawAsync(payload.ToJsonString()));
        Assert.Empty(Array(services).Messages);
    }

    // Finding 7: an old payload (path only, no kind) fails clearly instead of reading an OS path.
    [Fact]
    public async Task Finding07_OldPayloadWithoutAKind_FailsClearly()
    {
        using var services = Services();
        await File.WriteAllTextAsync(Path.Combine(_cwd, "path"), "cwd-copy");
        var mail = new QueuedStorageMail();
        mail.Subject("Queued").Html("<p>x</p>").AttachFromStorageDisk("two", "path");
        var payload = JsonNode.Parse(Payload(services, mail))!;
        var attachment = payload["data"]!["command"]!["attachments"]![0]!.AsObject();
        attachment.Remove("kind");
        attachment.Remove("v");
        attachment.Remove("disk");
        var queue = services.GetRequiredService<QueueManager>().Connection("sync");
        var previous = Environment.CurrentDirectory;
        Environment.CurrentDirectory = _cwd;
        try
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(async () => await queue.PushRawAsync(payload.ToJsonString()));
            Assert.Contains("attachment", error.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
        Assert.Empty(Array(services).Messages);
    }

    // Finding 7: file and data attachments still travel; an unknown kind is refused.
    [Fact]
    public async Task Finding07_FileAndDataAttachmentsStillTravel_UnknownKindsAreRefused()
    {
        using var services = Services();
        var file = Path.Combine(_root, "plain.txt");
        await File.WriteAllTextAsync(file, "plain file");
        var mail = new QueuedStorageMail();
        mail.Subject("Queued").Html("<p>x</p>").Attach(file).AttachData([1, 2, 3], "data.bin");
        await SendQueuedAsync(services, mail);
        var parts = Assert.Single(Array(services).Messages).Original.Parts;
        Assert.Equal("plain file", Encoding.UTF8.GetString(parts[0].Body.Span));
        Assert.Equal(new byte[] { 1, 2, 3 }, parts[1].Body.ToArray());

        var payload = JsonNode.Parse(Payload(services, new QueuedStorageMail().AttachFromStorage("x")))!;
        payload["data"]!["command"]!["attachments"]![0]!["kind"] = "teleport";
        var queue = services.GetRequiredService<QueueManager>().Connection("sync");
        await Assert.ThrowsAnyAsync<Exception>(async () => await queue.PushRawAsync(payload.ToJsonString()));
    }

    // Finding 37: Message.AttachFromStorage* are LaraNet additions (Laravel 12's Message has no storage helpers); they
    // read through the named or default disk and refuse paths the disk refuses.
    [Fact]
    public async Task Finding37_MessageStorageHelpers_ReadThroughTheDisk()
    {
        using var services = Services();
        var storage = services.GetRequiredService<IStorageManager>();
        await storage.Disk("two").PutAsync("doc.txt", "from-two");
        await storage.Disk("local").PutAsync("plain.txt", "from-local");
        var mailer = services.GetRequiredService<IMailManager>().Mailer("array");

        await mailer.HtmlAsync("<p>x</p>", m => m.To("ana@example.com").Subject("Direct")
            .AttachFromStorageDisk("two", "doc.txt", "renamed.txt", "text/plain")
            .AttachFromStorage("plain.txt"));

        var parts = Assert.Single(Array(services).Messages).Original.Parts.Where(p => p.FileName is not null).ToList();
        Assert.Equal(["renamed.txt", "plain.txt"], parts.Select(p => p.FileName));
        Assert.Equal("from-two", Encoding.UTF8.GetString(parts[0].Body.Span));
        Assert.Equal("text/plain", parts[0].ContentType);
        Assert.Equal("from-local", Encoding.UTF8.GetString(parts[1].Body.Span));
        await Assert.ThrowsAnyAsync<Exception>(() => mailer.HtmlAsync("<p>x</p>", m => m.To("ana@example.com").AttachFromStorageDisk("two", "../local/plain.txt")));
    }

    // Finding 37: storage assertions compare the disk, path, effective name and MIME exactly.
    [Fact]
    public void Finding37_StorageAssertions_CompareExactly()
    {
        var mail = new QueuedStorageMail();
        mail.AttachFromStorageDisk("two", "dir/report.pdf", mime: "application/pdf");
        mail.AttachFromStorage("plain.txt");
        Assert.True(mail.HasAttachmentFromStorageDisk("two", "dir/report.pdf", "report.pdf", "application/pdf"));
        Assert.True(mail.HasAttachmentFromStorageDisk("two", "dir/report.pdf", mime: "application/pdf"));
        Assert.False(mail.HasAttachmentFromStorageDisk("two", "dir/report.pdf"));
        Assert.False(mail.HasAttachmentFromStorageDisk("two", "dir/report.pdf", "other.pdf", "application/pdf"));
        Assert.False(mail.HasAttachmentFromStorageDisk(null, "dir/report.pdf", mime: "application/pdf"));
        Assert.True(mail.HasAttachmentFromStorage("plain.txt"));
        Assert.True(mail.HasAttachmentFromStorage("plain.txt", "plain.txt"));
        Assert.False(mail.HasAttachmentFromStorage("plain.txt", mime: "text/plain"));
        Assert.False(mail.HasAttachmentFromStorageDisk("local", "plain.txt"));
    }
}
