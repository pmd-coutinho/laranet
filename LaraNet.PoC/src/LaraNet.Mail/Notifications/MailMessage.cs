using System.Text.RegularExpressions;
using LaraNet.Core.Views;
using LaraNet.Mail;
using LaraNet.Mail.Mime;

namespace LaraNet.Notifications;

/// <summary>
/// Laravel's <c>MailMessage</c> (with <c>SimpleMessage</c>): the lines, action and salutation a mail notification is
/// made of, rendered with the <c>notifications::email</c> Markdown view, or with a view of the app's own.
/// </summary>
public sealed partial class MailMessage
{
    private readonly List<object> _introLines = [];
    private readonly List<object> _outroLines = [];
    private readonly Dictionary<string, object?> _viewData = new(StringComparer.Ordinal);

    // ---------------------------------------------------------------------------------- SimpleMessage

    /// <summary><c>info</c>, <c>success</c> or <c>error</c>.</summary>
    public string Level { get; private set; } = "info";

    public string? SubjectLine { get; private set; }

    public string? Greeting { get; private set; }

    public string? Salutation { get; private set; }

    /// <summary>The lines before the action: strings, or <see cref="HtmlContent"/> written as is.</summary>
    public IReadOnlyList<object> IntroLines => _introLines;

    /// <summary>The lines after the action.</summary>
    public IReadOnlyList<object> OutroLines => _outroLines;

    public string? ActionText { get; private set; }

    public string? ActionUrl { get; private set; }

    /// <summary>The button colour of the default view: the level for <c>success</c> and <c>error</c>, else <c>primary</c>.</summary>
    public string ActionColor => Level is "success" or "error" ? Level : "primary";

    /// <summary>The action URL without <c>mailto:</c> and <c>tel:</c> (<c>displayableActionUrl()</c>).</summary>
    public string DisplayableActionUrl => (ActionUrl ?? string.Empty).Replace("mailto:", string.Empty, StringComparison.Ordinal).Replace("tel:", string.Empty, StringComparison.Ordinal);

    /// <summary>The mailer to send with (<c>mailer($mailer)</c>); null is the default.</summary>
    public string? MailerName { get; private set; }

    public MailMessage Success()
    {
        Level = "success";
        return this;
    }

    public MailMessage Error()
    {
        Level = "error";
        return this;
    }

    public MailMessage WithLevel(string level)
    {
        Level = level ?? throw new ArgumentNullException(nameof(level));
        return this;
    }

    public MailMessage Subject(string subject)
    {
        SubjectLine = subject;
        return this;
    }

    public MailMessage Greet(string greeting)
    {
        Greeting = greeting;
        return this;
    }

    public MailMessage Salute(string salutation)
    {
        Salutation = salutation;
        return this;
    }

    /// <summary>Adds a line: before the action until there is one, after it from then on (<c>line()</c>).</summary>
    public MailMessage Line(string? line) => With(line);

    /// <summary>Adds a line written without encoding (a Laravel <c>Htmlable</c> line).</summary>
    public MailMessage Line(HtmlContent line) => With(line);

    public MailMessage LineIf(bool condition, string? line) => condition ? Line(line) : this;

    public MailMessage Lines(IEnumerable<string?> lines)
    {
        foreach (var line in lines)
            Line(line);
        return this;
    }

    public MailMessage LinesIf(bool condition, IEnumerable<string?> lines) => condition ? Lines(lines) : this;

    /// <summary>Adds the action button (<c>action($text, $url)</c>).</summary>
    public MailMessage Action(string text, string url)
    {
        ActionText = text;
        ActionUrl = url;
        return this;
    }

    public MailMessage Mailer(string? mailer)
    {
        MailerName = mailer;
        return this;
    }

    private MailMessage With(object? line)
    {
        var formatted = line is HtmlContent html ? (object)html : FormatLine((string?)line);
        (ActionText is null ? _introLines : _outroLines).Add(formatted);
        return this;
    }

    /// <summary><c>trim(implode(' ', array_map('trim', preg_split('/\r\n|\r|\n/', $line))))</c>.</summary>
    internal static string FormatLine(string? line)
        => string.Join(' ', LineBreaks().Split(line ?? string.Empty).Select(PhpTrim)).Trim(PhpTrimChars);

    private static readonly char[] PhpTrimChars = [' ', '\t', '\n', '\r', '\0', '\x0B'];

    private static string PhpTrim(string s) => s.Trim(PhpTrimChars);

    [GeneratedRegex("\r\n|\r|\n", RegexOptions.CultureInvariant)]
    private static partial Regex LineBreaks();

    // ---------------------------------------------------------------------------------- MailMessage

    /// <summary>The HTML view, when the message is not Markdown (<c>view($view)</c>).</summary>
    public Template? HtmlView { get; private set; }

    /// <summary>The text view that goes with <see cref="HtmlView"/>, or replaces the Markdown text part.</summary>
    public Template? TextView { get; private set; }

    /// <summary>A Markdown view of the app's own in place of <c>notifications::email</c> (<c>markdown($view)</c>).</summary>
    public Template? MarkdownView { get; private set; }

    /// <summary>The theme (<c>theme($theme)</c>); null is the mail options' theme.</summary>
    public string? Theme { get; private set; }

    public IReadOnlyList<Address> FromAddresses => _from;

    public IReadOnlyList<Address> ReplyToAddresses => _replyTo;

    public IReadOnlyList<Address> CcAddresses => _cc;

    public IReadOnlyList<Address> BccAddresses => _bcc;

    public IReadOnlyList<Attachment> Attachments => _attachments;

    public IReadOnlyList<string> Tags => _tags;

    public IReadOnlyDictionary<string, string> Metadata => _metadata;

    public int? PriorityLevel { get; private set; }

    /// <summary>Extra view data (<c>viewData</c>), for views of the app's own.</summary>
    public IReadOnlyDictionary<string, object?> ViewData => _viewData;

    private readonly List<Address> _from = [];
    private readonly List<Address> _replyTo = [];
    private readonly List<Address> _cc = [];
    private readonly List<Address> _bcc = [];
    private readonly List<Attachment> _attachments = [];
    private readonly List<string> _tags = [];
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);
    private readonly List<Action<MimeMessage>> _callbacks = [];

    internal IReadOnlyList<Action<MimeMessage>> Callbacks => _callbacks;

    /// <summary>Renders with an HTML view, and a text view when given (<c>view([$html, $text], $data)</c>).</summary>
    public MailMessage View(Template html, Template? text = null)
    {
        HtmlView = html ?? throw new ArgumentNullException(nameof(html));
        TextView = text;
        MarkdownView = null;
        return this;
    }

    /// <summary>Sends only a text part (<c>text($textView)</c>).</summary>
    public MailMessage Text(Template text)
    {
        TextView = text ?? throw new ArgumentNullException(nameof(text));
        return this;
    }

    /// <summary>Renders a Markdown view of the app's own (<c>markdown($view, $data)</c>).</summary>
    public MailMessage Markdown(Template view)
    {
        if (view is not IMarkdownMailView)
            throw new ArgumentException($"{view?.GetType().Name} is not a Markdown mail view (one that uses <x-mail::message>).", nameof(view));
        MarkdownView = view;
        HtmlView = null;
        return this;
    }

    public MailMessage WithTheme(string? theme)
    {
        Theme = theme;
        return this;
    }

    public MailMessage From(string address, string? name = null)
    {
        _from.Clear();
        _from.Add(new Address(address, name));
        return this;
    }

    public MailMessage ReplyTo(Recipients addresses)
    {
        _replyTo.AddRange(addresses.Addresses);
        return this;
    }

    public MailMessage Cc(Recipients addresses)
    {
        _cc.AddRange(addresses.Addresses);
        return this;
    }

    public MailMessage Bcc(Recipients addresses)
    {
        _bcc.AddRange(addresses.Addresses);
        return this;
    }

    public MailMessage Attach(string path, string? name = null, string? mime = null)
    {
        var attachment = Mail.Attachment.FromPath(path);
        if (name is not null)
            attachment = attachment.As(name);
        if (mime is not null)
            attachment = attachment.WithMime(mime);
        _attachments.Add(attachment);
        return this;
    }

    public MailMessage Attach(Attachment attachment)
    {
        _attachments.Add(attachment ?? throw new ArgumentNullException(nameof(attachment)));
        return this;
    }

    public MailMessage Attach(IAttachable attachable) => Attach(attachable.ToMailAttachment());

    public MailMessage AttachData(byte[] data, string name, string? mime = null)
    {
        var attachment = Mail.Attachment.FromData(data, name);
        if (mime is not null)
            attachment = attachment.WithMime(mime);
        _attachments.Add(attachment);
        return this;
    }

    public MailMessage Tag(string tag)
    {
        _tags.Add(tag);
        return this;
    }

    public MailMessage WithMetadata(string key, string value)
    {
        _metadata[key] = value;
        return this;
    }

    public MailMessage Priority(int level)
    {
        PriorityLevel = level;
        return this;
    }

    public MailMessage WithData(string key, object? value)
    {
        _viewData[key] = value;
        return this;
    }

    /// <summary>Changes the MIME message before it is sent (<c>withSymfonyMessage()</c>).</summary>
    public MailMessage WithMessage(Action<MimeMessage> callback)
    {
        _callbacks.Add(callback ?? throw new ArgumentNullException(nameof(callback)));
        return this;
    }

    /// <summary>Laravel's <c>toArray()</c>: the fields the default view reads.</summary>
    public IReadOnlyDictionary<string, object?> ToArray() => new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["level"] = Level,
        ["subject"] = SubjectLine,
        ["greeting"] = Greeting,
        ["salutation"] = Salutation,
        ["introLines"] = IntroLines,
        ["outroLines"] = OutroLines,
        ["actionText"] = ActionText,
        ["actionUrl"] = ActionUrl,
        ["displayableActionUrl"] = DisplayableActionUrl,
    };
}

/// <summary>
/// The compiled <c>notifications::email</c> view. The generated class of <c>vendor/notifications/email.blade.html</c>
/// (the package's, or the app's own when it publishes one) registers itself here from a module initializer.
/// </summary>
public static class NotificationMailViews
{
    private static Func<MailMessage, Template>? s_factory;

    /// <summary>Called by generated code; the app's own view replaces the package's.</summary>
    public static void Register(Func<MailMessage, Template> factory) => s_factory = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>The default view for <paramref name="message"/>.</summary>
    public static Template Create(MailMessage message)
        => (s_factory ?? throw new InvalidOperationException(
                "No notifications::email view was compiled: reference LaraNet.Mail as a package (its build files add the view), or add Views/vendor/notifications/email.blade.html to the app."))(message);
}
