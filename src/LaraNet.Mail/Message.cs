using System.Security.Cryptography;
using LaraNet.Mail.Mime;

namespace LaraNet.Mail;

/// <summary>
/// Laravel's <c>Illuminate\Mail\Message</c>: the message a send callback (and a mailable's build) fills in. While a
/// mail's views render, <see cref="Current"/> is the message being built, so a template can write
/// <c>&lt;img src="{{ Message.Current!.Embed(path) }}"&gt;</c> where Laravel's writes <c>$message-&gt;embed($path)</c>.
/// </summary>
public sealed class Message
{
    [ThreadStatic]
    private static Message? t_current;

    public Message() : this(new MimeMessage()) { }

    public Message(MimeMessage mime) => Mime = mime ?? throw new ArgumentNullException(nameof(mime));

    /// <summary>The message being built on this thread while its views render, or null.</summary>
    public static Message? Current => t_current;

    /// <summary>The underlying message (Laravel's <c>getSymfonyMessage()</c>).</summary>
    public MimeMessage Mime { get; }

    internal IServiceProvider? Services { get; init; }

    public Message From(Address address)
    {
        Mime.From.Clear();
        Mime.From.Add(address);
        return this;
    }

    public Message From(string address, string? name) => From(new Address(address, name));

    public Message Sender(Address address)
    {
        Mime.Sender = address;
        return this;
    }

    public Message ReturnPath(string address)
    {
        Mime.ReturnPath = new Address(address);
        return this;
    }

    /// <summary>Adds recipients; with <paramref name="replace"/>, replaces them (Laravel's <c>$override</c>).</summary>
    public Message To(Recipients addresses, bool replace = false) => Add(Mime.To, addresses, replace);

    public Message To(string address, string? name) => To(new Address(address, name));

    public Message ForgetTo()
    {
        Mime.To.Clear();
        return this;
    }

    public Message Cc(Recipients addresses, bool replace = false) => Add(Mime.Cc, addresses, replace);

    public Message Cc(string address, string? name) => Cc(new Address(address, name));

    public Message ForgetCc()
    {
        Mime.Cc.Clear();
        return this;
    }

    public Message Bcc(Recipients addresses, bool replace = false) => Add(Mime.Bcc, addresses, replace);

    public Message Bcc(string address, string? name) => Bcc(new Address(address, name));

    public Message ForgetBcc()
    {
        Mime.Bcc.Clear();
        return this;
    }

    public Message ReplyTo(Recipients addresses, bool replace = false) => Add(Mime.ReplyTo, addresses, replace);

    public Message ReplyTo(string address, string? name) => ReplyTo(new Address(address, name));

    public Message Subject(string subject)
    {
        Mime.Subject = subject;
        return this;
    }

    /// <summary>1 (highest) to 5 (lowest).</summary>
    public Message Priority(int level)
    {
        Mime.Priority = level;
        return this;
    }

    /// <summary>Attaches a file.</summary>
    public Message Attach(string path, string? name = null, string? mime = null)
    {
        var attachment = Attachment.FromPath(path);
        if (name is not null)
            attachment.As(name);
        if (mime is not null)
            attachment.WithMime(mime);
        return Attach(attachment);
    }

    /// <summary>Attaches an <see cref="Attachment"/> or anything <see cref="IAttachable"/>.</summary>
    public Message Attach(Attachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (attachment.Url is not null)
        {
            // M24: a URL attachment is downloaded when the mail is sent (ResolveAttachmentsAsync), never by blocking a
            // thread here; its place among the parts is kept.
            (_pendingUrls ??= []).Add((Mime.Parts.Count, attachment));
            Mime.Parts.Add(PendingPart);
            return this;
        }
        Mime.Parts.Add(attachment.ToPart(Services));
        return this;
    }

    private static readonly MimePart PendingPart = new(ReadOnlyMemory<byte>.Empty, "pending", "application/octet-stream");

    private List<(int Index, Attachment Attachment)>? _pendingUrls;

    /// <summary>Downloads the URL attachments, in place, before the message is sent.</summary>
    internal async Task ResolveAttachmentsAsync(CancellationToken cancellationToken)
    {
        if (_pendingUrls is not { Count: > 0 } pending)
            return;
        foreach (var (index, attachment) in pending)
            Mime.Parts[index] = await attachment.ToPartAsync(Services, cancellationToken: cancellationToken).ConfigureAwait(false);
        pending.Clear();
    }

    /// <summary>Attaches a file from the default storage disk.</summary>
    public Message AttachFromStorage(string path, string? name = null, string? mime = null)
        => AttachFromStorageDisk(null, path, name, mime);

    /// <summary>Attaches a file from a named storage disk.</summary>
    public Message AttachFromStorageDisk(string? disk, string path, string? name = null, string? mime = null)
    {
        var attachment = Attachment.FromStorageDisk(disk, path);
        if (name is not null)
            attachment.As(name);
        if (mime is not null)
            attachment.WithMime(mime);
        return Attach(attachment);
    }

    public Message Attach(IAttachable attachable) => Attach(attachable.ToMailAttachment());

    /// <summary>Attaches in-memory data.</summary>
    public Message AttachData(ReadOnlyMemory<byte> data, string name, string? mime = null)
    {
        Mime.Parts.Add(new MimePart(data, name, mime ?? MimeTypes.Guess(name)));
        return this;
    }

    /// <summary>Embeds a file and returns its <c>cid:</c> URL for the HTML.</summary>
    public string Embed(string path)
    {
        var id = NewContentId();
        Mime.Parts.Add(Attachment.FromPath(path).ToPart(inline: true, contentId: id));
        return "cid:" + id;
    }

    /// <summary>Embeds in-memory data and returns its <c>cid:</c> URL for the HTML.</summary>
    public string EmbedData(ReadOnlyMemory<byte> data, string name, string? mime = null)
    {
        var id = NewContentId();
        Mime.Parts.Add(new MimePart(data, name, mime ?? MimeTypes.Guess(name), inline: true, contentId: id));
        return "cid:" + id;
    }

    private static string NewContentId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + "@laranet";

    private Message Add(List<Address> list, Recipients addresses, bool replace)
    {
        if (replace)
            list.Clear();
        list.AddRange(addresses.Addresses);
        return this;
    }

    /// <summary>Makes this the <see cref="Current"/> message until the result is disposed.</summary>
    internal IDisposable MakeCurrent()
    {
        var previous = t_current;
        t_current = this;
        return new Restore(previous);
    }

    private sealed class Restore(Message? previous) : IDisposable
    {
        public void Dispose() => t_current = previous;
    }
}
