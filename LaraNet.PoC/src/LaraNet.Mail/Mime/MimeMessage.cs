namespace LaraNet.Mail.Mime;

/// <summary>An attachment or inline part of a message.</summary>
public sealed class MimePart
{
    public MimePart(ReadOnlyMemory<byte> body, string fileName, string contentType, bool inline = false, string? contentId = null)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        Body = body;
        FileName = fileName;
        // Symfony's DataPart splits the type into media type and subtype tokens; a value with anything else (a line
        // break, a parameter, a control character) would become header text, so it is refused.
        ContentType = MimeRules.ContentType(contentType, nameof(contentType));
        Inline = inline;
        ContentId = contentId is null ? null : MimeRules.Identifier(contentId, nameof(contentId));
    }

    public ReadOnlyMemory<byte> Body { get; }

    public string FileName { get; }

    public string ContentType { get; }

    /// <summary>An embedded part (<c>Content-Disposition: inline</c>), referenced from the HTML by <see cref="ContentId"/>.</summary>
    public bool Inline { get; }

    public string? ContentId { get; }
}

/// <summary>
/// A mail message: LaraNet's counterpart of Symfony's <c>Email</c>, which Laravel's <c>Message</c> wraps. The
/// transports write it with <see cref="MimeWriter"/>.
/// </summary>
public sealed class MimeMessage
{
    public List<Address> From { get; } = [];

    public Address? Sender { get; set; }

    public Address? ReturnPath { get; set; }

    public List<Address> To { get; } = [];

    public List<Address> Cc { get; } = [];

    public List<Address> Bcc { get; } = [];

    public List<Address> ReplyTo { get; } = [];

    public string? Subject { get; set; }

    /// <summary>1 (highest) to 5 (lowest), written as <c>X-Priority</c>; null writes nothing.</summary>
    public int? Priority { get; set; }

    public string? TextBody { get; set; }

    public string? HtmlBody { get; set; }

    /// <summary>Attachments and inline parts, in the order they were added.</summary>
    public List<MimePart> Parts { get; } = [];

    private readonly List<KeyValuePair<string, string>> _headers = [];
    private string? _messageId;

    /// <summary>Other headers, written in order after the standard ones. Change them with <see cref="SetHeader"/> and <see cref="AddHeader"/>, which check them.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers.AsReadOnly();

    /// <summary>
    /// The <c>Message-ID</c> without angle brackets; generated when the message is written if not set. It must be
    /// <c>id-left@id-right</c>, as Symfony's <c>IdentificationHeader</c> requires.
    /// </summary>
    public string? MessageId
    {
        get => _messageId;
        set => _messageId = value is null ? null : MimeRules.Identifier(value, nameof(value));
    }

    public DateTimeOffset? Date { get; set; }

    /// <summary>The value of a custom header, or null.</summary>
    public string? GetHeader(string name)
        => Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>Sets a custom header, replacing one of the same name.</summary>
    public void SetHeader(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Any(static c => c <= ' ' || c >= 127 || c == ':') || value.IndexOfAny(['\r', '\n']) >= 0)
            throw new ArgumentException($"Invalid header {name}.", nameof(name));
        _headers.RemoveAll(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));
        _headers.Add(new(name, value));
    }

    /// <summary>Adds a header, keeping others of the same name.</summary>
    public void AddHeader(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Any(static c => c <= ' ' || c >= 127 || c == ':') || value.IndexOfAny(['\r', '\n']) >= 0)
            throw new ArgumentException($"Invalid header {name}.", nameof(name));
        _headers.Add(new(name, value));
    }
}
