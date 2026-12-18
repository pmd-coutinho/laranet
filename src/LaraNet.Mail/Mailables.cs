using LaraNet.Core.Http.Client;
using LaraNet.Core.Views;
using LaraNet.Mail.Mime;
using LaraNet.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Mail;

/// <summary>Laravel's <c>Mailables\Envelope</c>: who a mailable is from and to, its subject, tags and metadata.</summary>
public sealed class Envelope
{
    public Address? From { get; init; }

    public IReadOnlyList<Address> To { get; init; } = [];

    public IReadOnlyList<Address> Cc { get; init; } = [];

    public IReadOnlyList<Address> Bcc { get; init; } = [];

    public IReadOnlyList<Address> ReplyTo { get; init; } = [];

    public string? Subject { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>Callbacks that receive the built message (Laravel's <c>using</c>).</summary>
    public IReadOnlyList<Action<MimeMessage>> Using { get; init; } = [];
}

/// <summary>
/// Laravel's <c>Mailables\Content</c>. Views are template instances: <see cref="Markdown"/> is a view that uses
/// <c>&lt;x-mail::...&gt;</c> components (its text part comes from the same view), <see cref="View"/> an HTML view,
/// <see cref="Text"/> a plain-text view, <see cref="HtmlString"/> literal HTML.
/// </summary>
public sealed class Content
{
    public Template? View { get; init; }

    /// <summary>The <c>html</c> argument: Laravel's alias of <c>view</c>.</summary>
    public Template? Html { get => View; init => View = value; }

    public Template? Text { get; init; }

    public Template? Markdown { get; init; }

    public string? HtmlString { get; init; }
}

/// <summary>Laravel's <c>Mailables\Headers</c>: the Message-ID, References and other text headers.</summary>
public sealed class Headers
{
    private readonly string? _messageId;
    private readonly IReadOnlyList<string> _references = [];

    /// <summary>The <c>Message-ID</c>, with or without angle brackets; <c>id-left@id-right</c>, checked as Symfony's <c>IdentificationHeader</c> does.</summary>
    public string? MessageId
    {
        get => _messageId;
        init => _messageId = value is null ? null : LaraNet.Mail.Mime.MimeRules.Identifier(value.Trim('<', '>'), nameof(MessageId));
    }

    /// <summary>The ids of the <c>References</c> header, each checked like <see cref="MessageId"/>.</summary>
    public IReadOnlyList<string> References
    {
        get => _references;
        init => _references = [.. (value ?? []).Select(static r => LaraNet.Mail.Mime.MimeRules.Identifier(r.Trim('<', '>'), nameof(References)))];
    }

    public IReadOnlyDictionary<string, string> Text { get; init; } = new Dictionary<string, string>();

    /// <summary>The <c>References</c> header value: each id in angle brackets.</summary>
    public string ReferencesString => string.Join(" ", References.Select(static r => "<" + r + ">"));
}

/// <summary>Something that can be attached to a mail (Laravel's <c>Attachable</c>).</summary>
public interface IAttachable
{
    Attachment ToMailAttachment();
}

/// <summary>Laravel's <c>Mail\Attachment</c>: a file or in-memory data, with an optional name and MIME type.</summary>
public sealed class Attachment
{
    private Attachment(string? path, Func<ReadOnlyMemory<byte>>? data, string? name, bool isStorage = false, string? storageDisk = null)
    {
        Path = path;
        Data = data;
        Name = name;
        IsStorage = isStorage;
        StorageDisk = storageDisk;
    }

    /// <summary>The file to attach, when the attachment is a file or storage path.</summary>
    public string? Path { get; }

    /// <summary>True when <see cref="Path"/> refers to a file on a <c>LaraNet.Storage</c> disk.</summary>
    public bool IsStorage { get; }

    /// <summary>The storage disk name when <see cref="IsStorage"/> is true; null for the default disk.</summary>
    public string? StorageDisk { get; }

    /// <summary>The bytes to attach, when the attachment is data.</summary>
    public Func<ReadOnlyMemory<byte>>? Data { get; }

    /// <summary>The file name the recipient sees.</summary>
    public string? Name { get; private set; }

    /// <summary>The MIME type; guessed from the name when null.</summary>
    public string? Mime { get; private set; }

    public static Attachment FromPath(string path) => new(path ?? throw new ArgumentNullException(nameof(path)), null, null);

    public static Attachment FromData(Func<ReadOnlyMemory<byte>> data, string? name = null) => new(null, data ?? throw new ArgumentNullException(nameof(data)), name);

    public static Attachment FromData(byte[] data, string? name = null) => FromData(() => data, name);

    /// <summary>Laravel's <c>Attachment::fromStorage($path)</c>: attaches a file from the default storage disk.</summary>
    public static Attachment FromStorage(string path)
        => new(path ?? throw new ArgumentNullException(nameof(path)), null, null, isStorage: true, storageDisk: null);

    /// <summary>Laravel's <c>Attachment::fromStorageDisk($disk, $path)</c>: attaches a file from a named storage disk.</summary>
    public static Attachment FromStorageDisk(string? disk, string path)
        => new(path ?? throw new ArgumentNullException(nameof(path)), null, null, isStorage: true, storageDisk: disk);

    /// <summary>The URL to fetch, when the attachment is a URL (<see cref="FromUrl"/>).</summary>
    public string? Url { get; private init; }

    /// <summary>
    /// M24: Laravel's <c>Attachment::fromUrl($url)</c>: the file at an <c>http</c> or <c>https</c> URL, fetched with the
    /// HTTP client when the mail is built (so <c>Http.Fake</c> answers it in tests). Guarded, unlike Laravel's
    /// <c>fopen</c>: a 30-second timeout, at most 5 redirects, at most <see cref="MailOptions.MaxUrlAttachmentBytes"/>
    /// bytes, and no loopback, private or reserved address after DNS and on every hop unless
    /// <see cref="MailOptions.AllowPrivateNetworkAttachments"/> is on. A failed response throws.
    /// </summary>
    public static Attachment FromUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"Attachment.FromUrl takes an absolute http or https URL, not [{url}].", nameof(url));
        var name = System.IO.Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        return new Attachment(null, null, string.IsNullOrEmpty(name) ? null : name) { Url = url };
    }

    /// <summary>Sets the file name.</summary>
    public Attachment As(string name)
    {
        Name = name;
        return this;
    }

    /// <summary>Sets the MIME type.</summary>
    public Attachment WithMime(string mime)
    {
        Mime = LaraNet.Mail.Mime.MimeRules.ContentType(mime, nameof(mime));
        return this;
    }

    /// <summary>Whether this attachment and another are the same file or data, with the same name and type.</summary>
    public bool IsEquivalent(Attachment other)
        => other is not null && Path == other.Path && Url == other.Url && IsStorage == other.IsStorage && StorageDisk == other.StorageDisk
            && Name == other.Name && Mime == other.Mime
            && (Data is null) == (other.Data is null) && (Data is null || Data().Span.SequenceEqual(other.Data!().Span));

    internal MimePart ToPart(IServiceProvider? services = null, bool inline = false, string? contentId = null)
    {
        var name = Name ?? (Path is not null ? System.IO.Path.GetFileName(Path) : "attachment");
        if (IsStorage)
        {
            var storage = services?.GetService<IStorageManager>()
                ?? throw new InvalidOperationException("Attaching from storage requires services.AddStorage().");
            var disk = storage.Disk(StorageDisk);
            var bytes = disk.GetAsync(Path!).GetAwaiter().GetResult()
                ?? throw new FileNotFoundException($"Storage file not found at path '{Path}' on disk '{StorageDisk ?? storage.DefaultDisk}'.", Path);
            var mime = Mime ?? disk.MimeTypeAsync(Path!).GetAwaiter().GetResult() ?? MimeTypes.Guess(name);
            return new MimePart(bytes, name, mime, inline, contentId);
        }

        if (Url is not null)
            throw new InvalidOperationException("A URL attachment is downloaded asynchronously when the mail is sent: use ToPartAsync.");

        var body = Path is not null ? File.ReadAllBytes(Path) : Data!();
        return new MimePart(body, name, Mime ?? MimeTypes.Guess(name), inline, contentId);
    }

    /// <summary>The part, with a URL attachment downloaded without blocking a thread.</summary>
    internal async Task<MimePart> ToPartAsync(IServiceProvider? services = null, bool inline = false, string? contentId = null, CancellationToken cancellationToken = default)
    {
        if (Url is null)
            return ToPart(services, inline, contentId);
        var name = Name ?? "attachment";
        return await FetchUrlAsync(services, name, inline, contentId, cancellationToken).ConfigureAwait(false);
    }

    // The download is the attachment's own request: no global options or global middleware (so an application-wide
    // token, header or base URL never reaches the attachment's host, which may come from user input) and TLS
    // verification pinned on, whatever the application configured. Laravel's fopen sees no HTTP client settings either.
    private async Task<MimePart> FetchUrlAsync(IServiceProvider? services, string name, bool inline, string? contentId, CancellationToken cancellationToken)
    {
        var options = services?.GetService<MailOptions>();
        var factory = services?.GetService<HttpFactory>() ?? new HttpFactory();
        var request = factory.WithoutGlobalConfiguration()
            .Timeout(TimeSpan.FromSeconds(30))
            .MaxRedirects(5)
            .MaxResponseSize(options?.MaxUrlAttachmentBytes ?? 10 * 1024 * 1024)
            .WithHeaders([new("Accept", "*/*")])
            .RequireTlsVerification();
        if (options is not { AllowPrivateNetworkAttachments: true })
            request.DenyPrivateNetworks();
        var response = (await request.GetAsync(Url!, ct: cancellationToken).ConfigureAwait(false)).Throw();
        var type = response.Header("Content-Type");
        // The server's type only when it is a valid type/subtype; otherwise the name's.
        var served = type.Split(';')[0].Trim();
        var mime = Mime ?? (IsValidType(served) ? served : MimeTypes.Guess(name));
        return new MimePart(response.BodyBytes, name, mime, inline, contentId);
    }

    private static bool IsValidType(string type)
    {
        if (type.Length == 0)
            return false;
        try
        {
            LaraNet.Mail.Mime.MimeRules.ContentType(type, nameof(type));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>The MIME types Symfony guesses from a file extension, for the common ones.</summary>
public static class MimeTypes
{
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain", [".csv"] = "text/csv", [".htm"] = "text/html", [".html"] = "text/html", [".ics"] = "text/calendar",
        [".md"] = "text/markdown", [".xml"] = "text/xml", [".json"] = "application/json", [".pdf"] = "application/pdf",
        [".zip"] = "application/zip", [".gz"] = "application/gzip", [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel", [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml", [".ico"] = "image/vnd.microsoft.icon", [".mp3"] = "audio/mpeg", [".mp4"] = "video/mp4",
    };

    /// <summary>The type for a file name, or <c>application/octet-stream</c>.</summary>
    public static string Guess(string fileName)
        => Types.TryGetValue(Path.GetExtension(fileName), out var type) ? type : "application/octet-stream";
}
