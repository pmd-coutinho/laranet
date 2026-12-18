using System.Reflection;
using LaraNet.Mail.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Mail;

/// <summary>Laravel's <c>config/mail.php</c>: the mailers, the default one, and the global addresses.</summary>
public sealed class MailOptions
{
    private readonly Dictionary<string, Func<IServiceProvider, MailOptions, ITransport>> _mailers = new(StringComparer.Ordinal);

    /// <summary>The default mailer (Laravel's <c>default</c>, <c>MAIL_MAILER</c>); Laravel's default is <c>log</c>.</summary>
    public string Default { get; set; } = "log";

    /// <summary>The From address of every message that has none (<c>from</c>).</summary>
    public Address? From { get; set; }

    /// <summary>The Reply-To of every message (<c>reply_to</c>).</summary>
    public Address? ReplyTo { get; set; }

    /// <summary>Sends every message to this address only, dropping Cc and Bcc (<c>to</c>, for development).</summary>
    public Address? To { get; set; }

    /// <summary>The Return-Path of every message (<c>return_path</c>).</summary>
    public string? ReturnPath { get; set; }

    /// <summary><c>config('app.name')</c>, which the mail layout shows.</summary>
    public string AppName { get; set; } = "Laravel";

    /// <summary><c>config('app.url')</c>, which the mail header links to.</summary>
    public string AppUrl { get; set; } = "http://localhost";

    /// <summary>
    /// M24: the most bytes <c>Attachment.FromUrl</c> downloads (10 MiB by default); a longer body fails the message
    /// instead of filling memory.
    /// </summary>
    public long MaxUrlAttachmentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// M24: lets <c>Attachment.FromUrl</c> fetch from loopback, private and other reserved addresses. Off by default, so a
    /// URL that reaches the mail from a user cannot read internal services (SSRF).
    /// </summary>
    public bool AllowPrivateNetworkAttachments { get; set; }

    /// <summary>The Markdown theme settings (<c>markdown</c>).</summary>
    public MarkdownOptions Markdown { get; } = new();

    /// <summary>The configured mailer names.</summary>
    public IReadOnlyCollection<string> MailerNames => _mailers.Keys;

    /// <summary>Adds a mailer that sends with any transport (Laravel's <c>Mail::extend</c>).</summary>
    public MailOptions Add(string name, Func<IServiceProvider, MailOptions, ITransport> transport)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _mailers[name] = transport ?? throw new ArgumentNullException(nameof(transport));
        return this;
    }

    /// <summary>Laravel's <c>Mail::extend($driver, $callback)</c>: the same as <see cref="Add"/>.</summary>
    public MailOptions Extend(string name, Func<IServiceProvider, MailOptions, ITransport> transport) => Add(name, transport);

    /// <summary>An <c>smtp</c> mailer.</summary>
    public MailOptions AddSmtp(string name, Action<SmtpOptions> configure)
    {
        var smtp = new SmtpOptions();
        configure(smtp);
        return Add(name, (services, _) => new SmtpTransport(smtp, services.GetService<TimeProvider>()));
    }

    /// <summary>A <c>log</c> mailer, writing to the logger category <paramref name="channel"/>.</summary>
    public MailOptions AddLog(string name = "log", string channel = "LaraNet.Mail")
        => Add(name, (services, _) => new LogTransport(
            services.GetService<ILoggerFactory>()?.CreateLogger(channel) ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            services.GetService<TimeProvider>()));

    /// <summary>An <c>array</c> mailer: messages stay in memory (<see cref="ArrayTransport.Messages"/>).</summary>
    public MailOptions AddArray(string name = "array") => Add(name, (services, _) => new ArrayTransport(services.GetService<TimeProvider>()));

    /// <summary>A <c>failover</c> mailer over other mailers.</summary>
    public MailOptions AddFailover(string name, IReadOnlyList<string> mailers, int retryAfter = 60)
        => Add(name, (services, _) => new FailoverTransport(Resolve(services, name, mailers), retryAfter, services.GetService<TimeProvider>()));

    /// <summary>A <c>roundrobin</c> mailer over other mailers.</summary>
    public MailOptions AddRoundRobin(string name, IReadOnlyList<string> mailers, int retryAfter = 60)
        => Add(name, (services, _) => new RoundRobinTransport(Resolve(services, name, mailers), retryAfter, services.GetService<TimeProvider>()));

    private static ITransport[] Resolve(IServiceProvider services, string name, IReadOnlyList<string> mailers)
    {
        var manager = services.GetRequiredService<IMailManager>();
        return [.. mailers.Select(m => m == name
            ? throw new InvalidOperationException($"The mailer [{name}] cannot include itself.")
            : manager.Mailer(m).Transport)];
    }

    internal Func<IServiceProvider, MailOptions, ITransport>? Find(string name) => _mailers.GetValueOrDefault(name);
}

/// <summary>Markdown mail themes: <c>default</c> is Laravel's, embedded; add others by name.</summary>
public sealed class MarkdownOptions
{
    private readonly Dictionary<string, string> _themes = new(StringComparer.Ordinal);

    /// <summary>The theme (<c>markdown.theme</c>).</summary>
    public string Theme { get; set; } = "default";

    /// <summary>
    /// Laravel's <c>Markdown::withSecuredEncoding()</c>: echoed values in a Markdown mail's HTML also have <c>\</c>,
    /// <c>[</c> and <c>]</c> escaped, so user data cannot become a Markdown link. Off by default, as in Laravel.
    /// </summary>
    public bool SecuredEncoding { get; set; }

    /// <summary>Adds a theme: the CSS the Markdown HTML is inlined with.</summary>
    public MarkdownOptions AddTheme(string name, string css)
    {
        _themes[name] = css;
        return this;
    }

    /// <summary>The CSS of a theme.</summary>
    public string Css(string? theme)
    {
        theme ??= Theme;
        if (_themes.TryGetValue(theme, out var css))
            return css;
        if (theme == "default")
            return DefaultCss.Value;
        throw new InvalidOperationException($"The mail theme [{theme}] is not defined. Add it with MailOptions.Markdown.AddTheme.");
    }

    private static readonly Lazy<string> DefaultCss = new(static () =>
    {
        using var stream = typeof(MarkdownOptions).Assembly.GetManifestResourceStream("laranet/mail/themes/default.css")
            ?? throw new InvalidOperationException("The default mail theme is missing from LaraNet.Mail.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });
}
