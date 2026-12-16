using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Localization;
using LaraNet.Core.Queue;
using LaraNet.Core.Views;
using LaraNet.Mail.Mime;

namespace LaraNet.Mail;

/// <summary>
/// Laravel's <c>Mailable</c>. Override <see cref="Envelope"/>, <see cref="Content"/>, <see cref="Attachments"/> and
/// <see cref="Headers"/> (or the older <see cref="Build"/>, with the fluent methods). Public properties of the
/// subclass are its data: the source generator writes the code that stores a queued mailable (LN280–LN299), so add
/// <see cref="IShouldQueue"/> to send it from a queue worker.
/// </summary>
public abstract partial class Mailable
{
    private readonly List<Address> _from = [];
    private readonly List<Address> _to = [];
    private readonly List<Address> _cc = [];
    private readonly List<Address> _bcc = [];
    private readonly List<Address> _replyTo = [];
    private readonly List<string> _tags = [];
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);
    private readonly List<Attachment> _attachments = [];
    private readonly List<Action<MimeMessage>> _callbacks = [];
    private string? _subject;
    private string? _locale;
    private string? _mailer;
    private int? _priority;
    private Template? _view;
    private Template? _textView;
    private Template? _markdown;
    private string? _html;
    private bool _preparing;
    private string? _notQueueable;
    private PreparedMailable? _prepared;

    // ---------------------------------------------------------------------------------------- definition

    /// <summary>Who the mail is from and to, and its subject.</summary>
    public virtual Envelope? Envelope() => null;

    /// <summary>The views the mail is made from.</summary>
    public virtual Content? Content() => null;

    /// <summary>The files to attach.</summary>
    public virtual IEnumerable<Attachment> Attachments() => [];

    /// <summary>The Message-ID, References and other headers.</summary>
    public virtual Headers? Headers() => null;

    /// <summary>The older way to define a mailable: call the fluent methods here.</summary>
    public virtual void Build() { }

    // ---------------------------------------------------------------------------------------- queue options

    /// <summary>The queue connection (Laravel's <c>$connection</c>); null is the default.</summary>
    public string? QueueConnection { get; set; }

    /// <summary>The queue (Laravel's <c>$queue</c>).</summary>
    public string? QueueName { get; set; }

    /// <summary>The delay before a queued mailable is sent (Laravel's <c>$delay</c>).</summary>
    public TimeSpan? QueueDelay { get; set; }

    /// <summary>Push the queued mailable only after the open transaction commits.</summary>
    public bool? QueueAfterCommit { get; set; }

    /// <summary>Attempts of the queued send (Laravel's <c>$tries</c>).</summary>
    public virtual int? Tries => null;

    /// <summary>Seconds before the queued send times out.</summary>
    public virtual int? Timeout => null;

    public virtual int? MaxExceptions => null;

    public virtual int[]? Backoff => null;

    public virtual DateTimeOffset? RetryUntil => null;

    /// <summary>Called when the queued send has failed for good (Laravel's <c>failed()</c>).</summary>
    public virtual void Failed(Exception exception) { }

    public Mailable OnConnection(string? connection)
    {
        QueueConnection = connection;
        return this;
    }

    public Mailable OnQueue(string? queue)
    {
        QueueName = queue;
        return this;
    }

    public Mailable Delay(TimeSpan delay)
    {
        QueueDelay = delay;
        return this;
    }

    public Mailable AfterCommit()
    {
        QueueAfterCommit = true;
        return this;
    }

    // ---------------------------------------------------------------------------------------- fluent API

    public Mailable From(Recipients address)
    {
        _from.AddRange(address.Addresses);
        return this;
    }

    public Mailable From(string address, string? name) => From(new Address(address, name));

    public Mailable To(Recipients address)
    {
        _to.AddRange(address.Addresses);
        return this;
    }

    public Mailable To(string address, string? name) => To(new Address(address, name));

    /// <summary>Sends to a user: Laravel's <c>to($user)</c> reads the user's email and name.</summary>
    public Mailable To(IMailRecipient recipient)
    {
        if (_locale is null && recipient is IHasLocalePreference preference && preference.PreferredLocale() is { } locale)
            _locale = locale;
        return To(Recipients.Of(recipient));
    }

    public Mailable Cc(Recipients address)
    {
        _cc.AddRange(address.Addresses);
        return this;
    }

    public Mailable Cc(string address, string? name) => Cc(new Address(address, name));

    public Mailable Bcc(Recipients address)
    {
        _bcc.AddRange(address.Addresses);
        return this;
    }

    public Mailable Bcc(string address, string? name) => Bcc(new Address(address, name));

    public Mailable ReplyTo(Recipients address)
    {
        _replyTo.AddRange(address.Addresses);
        return this;
    }

    public Mailable ReplyTo(string address, string? name) => ReplyTo(new Address(address, name));

    public Mailable Subject(string subject)
    {
        _subject = subject;
        return this;
    }

    /// <summary>The locale the mail renders in (M14).</summary>
    public Mailable Locale(string? locale)
    {
        _locale = locale;
        return this;
    }

    /// <summary>1 (highest) to 5 (lowest), as <c>X-Priority</c>.</summary>
    public Mailable Priority(int level = 3)
    {
        _priority = level;
        return this;
    }

    /// <summary>A Markdown view: one that uses <c>&lt;x-mail::...&gt;</c> components.</summary>
    public Mailable Markdown(Template view)
    {
        _markdown = view;
        NotQueueable(nameof(Markdown));
        return this;
    }

    public Mailable View(Template view)
    {
        _view = view;
        NotQueueable(nameof(View));
        return this;
    }

    public Mailable Html(string html)
    {
        _html = html;
        return this;
    }

    public Mailable Text(Template view)
    {
        _textView = view;
        NotQueueable(nameof(Text));
        return this;
    }

    public Mailable Attach(string path, string? name = null, string? mime = null)
    {
        var attachment = Attachment.FromPath(path);
        if (name is not null)
            attachment.As(name);
        if (mime is not null)
            attachment.WithMime(mime);
        return Attach(attachment);
    }

    public Mailable Attach(Attachment attachment)
    {
        if (!_attachments.Any(a => a.IsEquivalent(attachment)))
            _attachments.Add(attachment);
        return this;
    }

    public Mailable Attach(IAttachable attachable) => Attach(attachable.ToMailAttachment());

    public Mailable AttachMany(IEnumerable<Attachment> attachments)
    {
        foreach (var attachment in attachments)
            Attach(attachment);
        return this;
    }

    public Mailable AttachData(byte[] data, string name, string? mime = null)
    {
        var attachment = Attachment.FromData(data, name);
        if (mime is not null)
            attachment.WithMime(mime);
        return Attach(attachment);
    }

    /// <summary>Laravel's <c>attachFromStorage($path, $name, $options)</c>.</summary>
    public Mailable AttachFromStorage(string path, string? name = null, string? mime = null)
        => AttachFromStorageDisk(null, path, name, mime);

    /// <summary>Laravel's <c>attachFromStorageDisk($disk, $path, $name, $options)</c>.</summary>
    public Mailable AttachFromStorageDisk(string? disk, string path, string? name = null, string? mime = null)
    {
        var attachment = Attachment.FromStorageDisk(disk, path);
        if (name is not null)
            attachment.As(name);
        if (mime is not null)
            attachment.WithMime(mime);
        return Attach(attachment);
    }

    public Mailable Tag(string tag)
    {
        _tags.Add(tag);
        return this;
    }

    public Mailable Metadata(string key, string value)
    {
        _metadata[key] = value;
        return this;
    }

    /// <summary>The mailer to send with (a name from <c>AddMail</c>).</summary>
    public Mailable Mailer(string? mailer)
    {
        _mailer = mailer;
        return this;
    }

    /// <summary>A callback that receives the built message (Laravel's <c>withSymfonyMessage</c>).</summary>
    public Mailable WithMessage(Action<MimeMessage> callback)
    {
        _callbacks.Add(callback);
        NotQueueable(nameof(WithMessage));
        return this;
    }

    /// <summary>
    /// A view instance or a callback set outside <see cref="Build"/>, <see cref="Content"/> and <see cref="Envelope"/>
    /// cannot be stored on the queue (those three run again on the worker); queuing such a mailable throws at dispatch.
    /// </summary>
    private void NotQueueable(string method)
    {
        if (!_preparing)
            _notQueueable ??= method;
    }

    /// <summary>The Markdown theme (Laravel's <c>$theme</c>); null is the configured one.</summary>
    public string? Theme { get; set; }

    // ---------------------------------------------------------------------------------------- state

    public IReadOnlyList<Address> FromAddresses => _from;

    public IReadOnlyList<Address> ToAddresses => _to;

    public IReadOnlyList<Address> CcAddresses => _cc;

    public IReadOnlyList<Address> BccAddresses => _bcc;

    public IReadOnlyList<Address> ReplyToAddresses => _replyTo;

    public string? SubjectLine => _subject;

    public string? LocaleName => _locale;

    public string? MailerName => _mailer;

    public int? PriorityLevel => _priority;

    public IReadOnlyList<string> Tags => _tags;

    public IReadOnlyDictionary<string, string> MetadataValues => _metadata;

    public IReadOnlyList<Attachment> AttachmentList => _attachments;

    // M19 phase 2b: as Laravel's hasRecipient, the envelope's addresses count too, so a mailable that a test's mail
    // fake recorded (and so never prepared) is matched by the recipients its Envelope() names.
    public bool HasFrom(string address, string? name = null)
        => HasRecipient(_from, address, name) || (Envelope()?.From is { } from && HasRecipient([from], address, name));

    public bool HasTo(string address, string? name = null) => HasRecipient(_to, address, name) || HasRecipient(Envelope()?.To, address, name);

    public bool HasCc(string address, string? name = null) => HasRecipient(_cc, address, name) || HasRecipient(Envelope()?.Cc, address, name);

    public bool HasBcc(string address, string? name = null) => HasRecipient(_bcc, address, name) || HasRecipient(Envelope()?.Bcc, address, name);

    public bool HasReplyTo(string address, string? name = null) => HasRecipient(_replyTo, address, name) || HasRecipient(Envelope()?.ReplyTo, address, name);

    public bool HasSubject(string subject) => _subject == subject || Envelope()?.Subject == subject;

    public bool HasTag(string tag) => _tags.Contains(tag) || (Envelope()?.Tags.Contains(tag) ?? false);

    public bool HasMetadata(string key, string value)
        => (_metadata.TryGetValue(key, out var v) && v == value) || (Envelope()?.Metadata.TryGetValue(key, out var e) == true && e == value);

    public bool HasAttachment(string path) => _attachments.Any(a => !a.IsStorage && a.Path == path);

    /// <summary>
    /// Laravel's <c>hasAttachment(Attachment)</c>: an equivalent attachment (same source, name and MIME type) among
    /// those returned by <see cref="Attachments"/> or added fluently.
    /// </summary>
    public bool HasAttachment(Attachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return Attachments().Concat(_attachments).Any(a => a.IsEquivalent(attachment));
    }

    public bool HasAttachmentFromStorage(string path, string? name = null, string? mime = null)
        => HasAttachmentFromStorageDisk(null, path, name, mime);

    /// <summary>
    /// Laravel's <c>hasAttachmentFromStorageDisk</c>: an attachment added with AttachFromStorage(Disk) whose disk and
    /// path match exactly, whose effective name equals <paramref name="name"/> (the path's basename when omitted on
    /// either side) and whose MIME type equals <paramref name="mime"/> (null matches only an attachment without one).
    /// </summary>
    public bool HasAttachmentFromStorageDisk(string? disk, string path, string? name = null, string? mime = null)
        => _attachments.Any(a =>
            a.IsStorage && a.StorageDisk == disk && a.Path == path &&
            (a.Name ?? BaseName(a.Path)) == (name ?? BaseName(path)) && a.Mime == mime);

    private static string BaseName(string path) => path.TrimEnd('/')[(path.TrimEnd('/').LastIndexOf('/') + 1)..];

    public bool HasAttachedData(byte[] data, string name)
        => _attachments.Any(a => a.Data is not null && a.Name == name && a.Data().Span.SequenceEqual(data));

    private static bool HasRecipient(IReadOnlyList<Address>? list, string address, string? name)
        => list is not null && list.Any(a => string.Equals(a.Email, address, StringComparison.OrdinalIgnoreCase) && (name is null || a.Name == name));

    // ---------------------------------------------------------------------------------------- sending

    /// <summary>Sends with the given mailer, at once (Laravel's <c>send</c>).</summary>
    public Task<Transport.SentMessage?> SendAsync(IMailer mailer, CancellationToken cancellationToken = default)
        => (mailer ?? throw new ArgumentNullException(nameof(mailer))).SendNowAsync(this, cancellationToken);

    /// <summary>The HTML the mail renders to (Laravel's <c>render()</c>, and the browser preview).</summary>
    public string Render(IServiceProvider services)
    {
        var mailer = (Mailer)((IMailManager)services.GetService(typeof(IMailManager))!
            ?? throw new InvalidOperationException("Call services.AddMail(...) before rendering a mailable.")).Mailer(_mailer);
        var built = Prepare();
        return mailer.RenderBody(built, new Message()).Html ?? string.Empty;
    }

    /// <summary>
    /// Laravel's <c>prepareMailableForDelivery</c>: runs <see cref="Build"/>, then copies the envelope, content,
    /// attachments and headers into the fluent state.
    /// </summary>
    internal PreparedMailable Prepare()
    {
        if (_prepared is not null)
            return _prepared;
        _preparing = true;
        try
        {
            Build();
        }
        finally
        {
            _preparing = false;
        }
        if (Headers() is { } headers)
        {
            _callbacks.Add(message =>
            {
                if (headers.MessageId is { } id)
                    message.MessageId = id.Trim('<', '>');
                if (headers.References.Count > 0)
                    message.SetHeader("References", headers.ReferencesString);
                foreach (var (key, value) in headers.Text)
                    message.AddHeader(key, value);
            });
        }
        if (Envelope() is { } envelope)
        {
            if (envelope.From is { } from)
                _from.Add(from);
            _to.AddRange(envelope.To);
            _cc.AddRange(envelope.Cc);
            _bcc.AddRange(envelope.Bcc);
            _replyTo.AddRange(envelope.ReplyTo);
            if (envelope.Subject is { } subject)
                _subject = subject;
            _tags.AddRange(envelope.Tags);
            foreach (var (key, value) in envelope.Metadata)
                _metadata[key] = value;
            _callbacks.AddRange(envelope.Using);
        }
        if (Content() is { } content)
        {
            if (content.View is { } view)
                _view = view;
            if (content.Markdown is { } markdown)
                _markdown = markdown;
            if (content.Text is { } text)
                _textView = text;
            if (content.HtmlString is { } html)
                _html = html;
        }
        foreach (var attachment in Attachments())
            Attach(attachment);
        if (_view is null && _markdown is null && _textView is null && _html is null)
            throw new InvalidOperationException($"Invalid view: the mailable {GetType().Name} has no content. Override Content() (or call View, Markdown, Text or Html in Build()).");
        return _prepared = new PreparedMailable(this, _view, _textView, _markdown, _html);
    }

    /// <summary>Laravel's buildFrom, buildRecipients, buildSubject, buildTags, buildMetadata, runCallbacks and buildAttachments.</summary>
    internal void Fill(Message message)
    {
        if (_from.Count > 0)
            message.From(_from[0]);
        foreach (var address in _to)
            message.To(address);
        foreach (var address in _cc)
            message.Cc(address);
        foreach (var address in _bcc)
            message.Bcc(address);
        foreach (var address in _replyTo)
            message.ReplyTo(address);
        message.Subject(_subject ?? DefaultSubject(GetType().Name));
        if (_priority is { } priority)
            message.Priority(priority);
        foreach (var tag in _tags)
            message.Mime.AddHeader("X-Tag", tag);
        foreach (var (key, value) in _metadata)
            message.Mime.AddHeader("X-Metadata-" + key, value);
        foreach (var callback in _callbacks)
            callback(message.Mime);
        foreach (var attachment in _attachments)
            message.Attach(attachment);
    }

    /// <summary><c>Str::title(Str::snake(class_basename($this), ' '))</c>.</summary>
    internal static string DefaultSubject(string className)
    {
        var tick = className.IndexOf('`');
        if (tick >= 0)
            className = className[..tick];
        var words = UpperBoundary().Replace(className, "$1 ").ToLowerInvariant();
        var builder = new StringBuilder(words.Length);
        var start = true;
        foreach (var c in words)
        {
            builder.Append(start ? char.ToUpper(c, CultureInfo.InvariantCulture) : c);
            start = !char.IsLetterOrDigit(c) && c != '\'';
        }
        return builder.ToString();
    }

    [GeneratedRegex("(.)(?=[A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex UpperBoundary();
}

/// <summary>A mailable after <see cref="Mailable.Prepare"/>: its views.</summary>
internal sealed record PreparedMailable(Mailable Mailable, Template? View, Template? TextView, Template? Markdown, string? Html);
