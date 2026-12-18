using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using LaraNet.Core.Events;
using LaraNet.Core.Localization;
using LaraNet.Core.Queue;
using LaraNet.Core.Views;
using LaraNet.Mail.Mime;
using LaraNet.Mail.Rendering;
using LaraNet.Mail.Transport;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Mail;

/// <summary>One mailer (Laravel's <c>Illuminate\Mail\Mailer</c>): a transport and the global addresses.</summary>
public interface IMailer
{
    /// <summary>The mailer's name in <c>AddMail</c>.</summary>
    string Name { get; }

    /// <summary>The transport messages go through (Laravel's <c>getSymfonyTransport</c>/<c>setSymfonyTransport</c>).</summary>
    ITransport Transport { get; set; }

    PendingMail To(Recipients users);

    PendingMail To(IMailRecipient user);

    PendingMail Cc(Recipients users);

    PendingMail Bcc(Recipients users);

    /// <summary>Sends a mailable, or queues it when it is <see cref="IShouldQueue"/>. Returns null when queued or cancelled.</summary>
    Task<SentMessage?> SendAsync(Mailable mailable, CancellationToken cancellationToken = default);

    /// <summary>Sends a mailable now, even when it is <see cref="IShouldQueue"/>. Returns null when a <see cref="MessageSending"/> listener cancelled it.</summary>
    Task<SentMessage?> SendNowAsync(Mailable mailable, CancellationToken cancellationToken = default);

    /// <summary><c>Mail::send($view, $data, $callback)</c> with typed views: an HTML view, a text view, or both.</summary>
    Task<SentMessage?> SendAsync(Template? html, Template? text, Action<Message> callback, CancellationToken cancellationToken = default);

    Task<SentMessage?> HtmlAsync(string html, Action<Message> callback, CancellationToken cancellationToken = default);

    Task<SentMessage?> RawAsync(string text, Action<Message> callback, CancellationToken cancellationToken = default);

    Task<SentMessage?> PlainAsync(Template text, Action<Message> callback, CancellationToken cancellationToken = default);

    /// <summary>Renders a view as mail renders it (Laravel's <c>Mail::render</c>).</summary>
    string Render(Template view);

    /// <summary>Queues a mailable through M16's queue.</summary>
    Task QueueAsync(Mailable mailable, string? queue = null, CancellationToken cancellationToken = default);

    /// <summary>Queues a mailable to be sent after a delay.</summary>
    Task LaterAsync(TimeSpan delay, Mailable mailable, string? queue = null, CancellationToken cancellationToken = default);

    void AlwaysFrom(string address, string? name = null);

    void AlwaysReplyTo(string address, string? name = null);

    void AlwaysReturnPath(string address);

    void AlwaysTo(string address, string? name = null);
}

/// <summary>The <c>Mail</c> facade (Laravel's <c>MailManager</c>): the mailers, and the default one's methods.</summary>
public interface IMailManager : IMailer
{
    /// <summary>A mailer by name; null is the default.</summary>
    IMailer Mailer(string? name = null);

    /// <summary>The default mailer's name.</summary>
    string DefaultDriver { get; set; }

    /// <summary>Forgets a built mailer, so the next call builds it again.</summary>
    void Purge(string? name = null);

    void ForgetMailers();
}

/// <summary>Laravel's <c>PendingMail</c>: recipients and a locale, then send or queue a mailable.</summary>
public sealed class PendingMail(IMailer mailer)
{
    private readonly List<Address> _to = [];
    private readonly List<Address> _cc = [];
    private readonly List<Address> _bcc = [];
    private string? _locale;

    public PendingMail Locale(string? locale)
    {
        _locale = locale;
        return this;
    }

    public PendingMail To(Recipients users)
    {
        _to.AddRange(users.Addresses);
        return this;
    }

    /// <summary>Also takes the user's preferred locale when none is set, as Laravel does.</summary>
    public PendingMail To(IMailRecipient user)
    {
        if (_locale is null && user is IHasLocalePreference preference)
            _locale = preference.PreferredLocale();
        return To(Recipients.Of(user));
    }

    public PendingMail Cc(Recipients users)
    {
        _cc.AddRange(users.Addresses);
        return this;
    }

    public PendingMail Bcc(Recipients users)
    {
        _bcc.AddRange(users.Addresses);
        return this;
    }

    public Task<SentMessage?> SendAsync(Mailable mailable, CancellationToken cancellationToken = default)
        => mailer.SendAsync(Fill(mailable), cancellationToken);

    public Task<SentMessage?> SendNowAsync(Mailable mailable, CancellationToken cancellationToken = default)
        => mailer.SendNowAsync(Fill(mailable), cancellationToken);

    public Task QueueAsync(Mailable mailable, CancellationToken cancellationToken = default)
        => mailer.QueueAsync(Fill(mailable), cancellationToken: cancellationToken);

    public Task LaterAsync(TimeSpan delay, Mailable mailable, CancellationToken cancellationToken = default)
        => mailer.LaterAsync(delay, Fill(mailable), cancellationToken: cancellationToken);

    private Mailable Fill(Mailable mailable)
    {
        mailable.To(_to.ToArray()).Cc(_cc.ToArray()).Bcc(_bcc.ToArray());
        if (_locale is not null)
            mailable.Locale(_locale);
        return mailable;
    }
}

/// <summary>Dispatched before a message is sent; a listener returning <c>false</c> (through <c>Until</c>) cancels it.</summary>
public sealed record MessageSending(MimeMessage Message, Mailable? Mailable);

/// <summary>Dispatched after a message was sent.</summary>
public sealed record MessageSent(SentMessage Sent, Mailable? Mailable);

/// <summary>A mailer: renders views into a <see cref="Message"/> and hands it to the transport.</summary>
public sealed partial class Mailer : IMailer
{
    private readonly IServiceProvider _services;
    private readonly MailOptions _options;
    private Address? _from;
    private Address? _replyTo;
    private string? _returnPath;
    private Address? _to;

    internal Mailer(string name, ITransport transport, MailOptions options, IServiceProvider services)
    {
        Name = name;
        Transport = transport;
        _options = options;
        _services = services;
        _from = options.From;
        _replyTo = options.ReplyTo;
        _returnPath = options.ReturnPath;
        _to = options.To;
    }

    public string Name { get; }

    public ITransport Transport { get; set; }

    /// <summary>The manager that built this mailer: where a test's mail fake is installed (M19).</summary>
    internal MailManager? Manager { get; init; }

    /// <summary>
    /// M19: under <c>Mail.Fake</c>, records <paramref name="mailable"/> instead of sending or queuing it, as Laravel's
    /// <c>MailFake</c> does, with the mailer it went through. False outside tests.
    /// </summary>
    private bool Faked(Mailable mailable, bool queued)
    {
        // TestingHooks.On first and alone: the trimmer folds it to false and removes the rest (see FakeSeams.cs).
        if (!LaraNet.Core.Http.TestingHooks.On)
            return false;
        if (Manager?.Fake is not { } fake)
            return false;
        fake.Record(mailable, mailable.MailerName ?? Name, queued);
        return true;
    }

    /// <summary>
    /// M19: under <c>Mail.Fake</c>, <c>RawAsync</c> and a view sent with <c>SendAsync</c> are dropped, as Laravel's
    /// <c>MailFake::raw</c> and <c>send</c> drop them (<c>HtmlAsync</c> and <c>PlainAsync</c> are sent, see SendViewAsync).
    /// </summary>
    private bool Dropped => LaraNet.Core.Http.TestingHooks.On && Manager?.Fake is not null;

    public void AlwaysFrom(string address, string? name = null) => _from = new Address(address, name);

    public void AlwaysReplyTo(string address, string? name = null) => _replyTo = new Address(address, name);

    public void AlwaysReturnPath(string address) => _returnPath = address;

    public void AlwaysTo(string address, string? name = null) => _to = new Address(address, name);

    public PendingMail To(Recipients users) => new PendingMail(this).To(users);

    public PendingMail To(IMailRecipient user) => new PendingMail(this).To(user);

    public PendingMail Cc(Recipients users) => new PendingMail(this).Cc(users);

    public PendingMail Bcc(Recipients users) => new PendingMail(this).Bcc(users);

    public async Task<SentMessage?> SendAsync(Mailable mailable, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mailable);
        if (Faked(mailable, queued: mailable is IShouldQueue))
            return null;
        if (mailable is IShouldQueue)
        {
            await QueueAsync(mailable, cancellationToken: cancellationToken).ConfigureAwait(false);
            return null;
        }
        return await SendNowAsync(mailable, cancellationToken).ConfigureAwait(false);
    }

    public Task<SentMessage?> SendNowAsync(Mailable mailable, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mailable);
        if (Faked(mailable, queued: false))
            return Task.FromResult<SentMessage?>(null);
        // Laravel's Mailable::send: a mailable names its own mailer.
        if (mailable.MailerName is { } name && name != Name)
            return _services.GetRequiredService<IMailManager>().Mailer(name).SendNowAsync(mailable.Mailer(null), cancellationToken);
        var prepared = mailable.Prepare();
        var message = CreateMessage();
        mailable.Fill(message);
        var body = RenderBody(prepared, message);
        return DeliverAsync(message, body.Html, body.Text, mailable, cancellationToken);
    }

    public Task<SentMessage?> SendAsync(Template? html, Template? text, Action<Message> callback, CancellationToken cancellationToken = default)
    {
        if (html is null && text is null)
            throw new ArgumentException("Invalid view: give an HTML view, a text view, or both.");
        return Dropped ? Task.FromResult<SentMessage?>(null) : SendViewAsync(html, text, callback, cancellationToken);
    }

    // M19: Laravel's MailFake has no html() or plain(), so its __call hands them to the real mailer, which sends them;
    // send($view) and raw() are the fake's own and drop the message. HtmlAsync and PlainAsync therefore skip Dropped.
    private Task<SentMessage?> SendViewAsync(Template? html, Template? text, Action<Message> callback, CancellationToken cancellationToken)
    {
        var message = CreateMessage();
        callback?.Invoke(message);
        using (message.MakeCurrent())
        {
            var htmlBody = html is null ? null : RenderView(html, null);
            var textBody = text is null ? null : RenderView(text, null);
            return DeliverAsync(message, htmlBody, textBody, null, cancellationToken);
        }
    }

    public Task<SentMessage?> HtmlAsync(string html, Action<Message> callback, CancellationToken cancellationToken = default)
    {
        var message = CreateMessage();
        callback?.Invoke(message);
        return DeliverAsync(message, html, null, null, cancellationToken);
    }

    public Task<SentMessage?> RawAsync(string text, Action<Message> callback, CancellationToken cancellationToken = default)
    {
        if (Dropped)
            return Task.FromResult<SentMessage?>(null);
        var message = CreateMessage();
        callback?.Invoke(message);
        return DeliverAsync(message, null, text, null, cancellationToken);
    }

    public Task<SentMessage?> PlainAsync(Template text, Action<Message> callback, CancellationToken cancellationToken = default)
        => SendViewAsync(null, text ?? throw new ArgumentNullException(nameof(text)), callback, cancellationToken);

    public string Render(Template view) => RenderView(view, null);

    public async Task QueueAsync(Mailable mailable, string? queue = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mailable);
        if (Faked(mailable, queued: true))
            return;
        if (mailable.QueueDelay is { } delay)
        {
            await LaterAsync(delay, mailable, queue, cancellationToken).ConfigureAwait(false);
            return;
        }
        await PushAsync(mailable, queue, null, cancellationToken).ConfigureAwait(false);
    }

    public Task LaterAsync(TimeSpan delay, Mailable mailable, string? queue = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mailable);
        return Faked(mailable, queued: true) ? Task.CompletedTask : PushAsync(mailable, queue, delay, cancellationToken);
    }

    private async Task PushAsync(Mailable mailable, string? queue, TimeSpan? delay, CancellationToken cancellationToken)
    {
        // Laravel's Mailer::queue: the queued mailable remembers this mailer.
        mailable.Mailer(mailable.MailerName ?? Name);
        var bus = _services.GetService<IBus>()
            ?? throw new InvalidOperationException("Queued mail needs the queue: call services.AddQueue(...) (M16).");
        var job = new SendQueuedMailable(mailable);
        var dispatch = bus.Dispatch(job)
            .OnConnection(mailable.QueueConnection)
            .OnQueue(queue ?? mailable.QueueName)
            .WithCancellation(cancellationToken);
        if (delay is { } d)
            dispatch = dispatch.Delay(d);
        if (mailable.QueueAfterCommit == true)
            dispatch = dispatch.AfterCommit();
        await dispatch.SendAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------- building

    /// <summary>Laravel's <c>createMessage</c>: the global From, Reply-To and Return-Path.</summary>
    internal Message CreateMessage()
    {
        var message = new Message { Services = _services };
        if (_from is { } from)
            message.From(from);
        if (_replyTo is { } replyTo)
            message.ReplyTo(replyTo);
        if (_returnPath is { } returnPath)
            message.ReturnPath(returnPath);
        return message;
    }

    /// <summary>Renders a prepared mailable's HTML and text parts (Laravel's <c>buildView</c> and <c>addContent</c>).</summary>
    internal (string? Html, string? Text) RenderBody(PreparedMailable prepared, Message message)
    {
        var locale = prepared.Mailable.LocaleName;
        using var current = message.MakeCurrent();
        if (prepared.Markdown is { } markdown)
        {
            var renderer = Renderer;
            var html = renderer.RenderMarkdownHtml(markdown, prepared.Mailable.Theme, locale);
            var text = prepared.TextView is { } textView ? renderer.RenderView(textView, locale) : renderer.RenderMarkdownText(markdown, locale);
            return (html, text);
        }
        var htmlBody = prepared.Html ?? (prepared.View is { } view ? Renderer.RenderView(view, locale) : null);
        var textBody = prepared.TextView is { } plain ? Renderer.RenderView(plain, locale) : null;
        return (htmlBody, textBody);
    }

    private string RenderView(Template view, string? locale) => Renderer.RenderView(view, locale);

    internal MailRenderer Renderer => _renderer ??= new MailRenderer(_options, _services);

    private MailRenderer? _renderer;

    private async Task<SentMessage?> DeliverAsync(Message message, string? html, string? text, Mailable? mailable, CancellationToken cancellationToken)
    {
        await message.ResolveAttachmentsAsync(cancellationToken).ConfigureAwait(false);
        if (html is not null)
            message.Mime.HtmlBody = html;
        if (text is not null)
            message.Mime.TextBody = text;
        if (_to is { } to)
        {
            message.ForgetTo().To(to, replace: true).ForgetCc().ForgetBcc();
        }
        var events = _services.GetService<IEventDispatcher>();
        if (events is not null && events.HasListeners<MessageSending>())
        {
            var sending = new MessageSending(message.Mime, mailable);
            if (events is EventDispatcher dispatcher)
            {
                if (dispatcher.Until(sending) is false)
                    return null;
            }
            else
            {
                events.Dispatch(sending);
            }
        }
        var sent = await Transport.SendAsync(message.Mime, null, cancellationToken).ConfigureAwait(false);
        if (events is not null && events.HasListeners<MessageSent>())
            events.Dispatch(new MessageSent(sent, mailable));
        return sent;
    }
}

/// <summary>The <c>Mail</c> facade: builds each mailer once and forwards the rest to the default one.</summary>
public sealed class MailManager(MailOptions options, IServiceProvider services) : IMailManager
{
    private readonly ConcurrentDictionary<string, Lazy<Mailer>> _mailers = new(StringComparer.Ordinal);
    private string? _default;

    public string DefaultDriver
    {
        get => _default ?? options.Default;
        set => _default = value;
    }

    public IMailer Mailer(string? name = null)
    {
        name ??= DefaultDriver;
        return _mailers.GetOrAdd(name, n => new Lazy<Mailer>(() => Build(n))).Value;
    }

    public void Purge(string? name = null) => _mailers.TryRemove(name ?? DefaultDriver, out _);

    public void ForgetMailers() => _mailers.Clear();

    /// <summary>M19: the test's mail fake (<c>Mail.Fake</c>), read only behind <c>TestingHooks.On</c>.</summary>
    internal IMailFakeSeam? Fake { get; set; }

    private Mailer Build(string name)
    {
        var factory = options.Find(name) ?? throw new InvalidOperationException($"Mailer [{name}] is not defined.");
        return new Mailer(name, factory(services, options), options, services) { Manager = this };
    }

    private IMailer Default => Mailer();

    public string Name => Default.Name;

    public ITransport Transport
    {
        get => Default.Transport;
        set => Default.Transport = value;
    }

    public PendingMail To(Recipients users) => Default.To(users);

    public PendingMail To(IMailRecipient user) => Default.To(user);

    public PendingMail Cc(Recipients users) => Default.Cc(users);

    public PendingMail Bcc(Recipients users) => Default.Bcc(users);

    public Task<SentMessage?> SendAsync(Mailable mailable, CancellationToken cancellationToken = default)
        => (mailable.MailerName is { } name ? Mailer(name) : Default).SendAsync(mailable, cancellationToken);

    public Task<SentMessage?> SendNowAsync(Mailable mailable, CancellationToken cancellationToken = default)
        => (mailable.MailerName is { } name ? Mailer(name) : Default).SendNowAsync(mailable, cancellationToken);

    public Task<SentMessage?> SendAsync(Template? html, Template? text, Action<Message> callback, CancellationToken cancellationToken = default)
        => Default.SendAsync(html, text, callback, cancellationToken);

    public Task<SentMessage?> HtmlAsync(string html, Action<Message> callback, CancellationToken cancellationToken = default)
        => Default.HtmlAsync(html, callback, cancellationToken);

    public Task<SentMessage?> RawAsync(string text, Action<Message> callback, CancellationToken cancellationToken = default)
        => Default.RawAsync(text, callback, cancellationToken);

    public Task<SentMessage?> PlainAsync(Template text, Action<Message> callback, CancellationToken cancellationToken = default)
        => Default.PlainAsync(text, callback, cancellationToken);

    public string Render(Template view) => Default.Render(view);

    public Task QueueAsync(Mailable mailable, string? queue = null, CancellationToken cancellationToken = default)
        => (mailable.MailerName is { } name ? Mailer(name) : Default).QueueAsync(mailable, queue, cancellationToken);

    public Task LaterAsync(TimeSpan delay, Mailable mailable, string? queue = null, CancellationToken cancellationToken = default)
        => (mailable.MailerName is { } name ? Mailer(name) : Default).LaterAsync(delay, mailable, queue, cancellationToken);

    public void AlwaysFrom(string address, string? name = null) => Default.AlwaysFrom(address, name);

    public void AlwaysReplyTo(string address, string? name = null) => Default.AlwaysReplyTo(address, name);

    public void AlwaysReturnPath(string address) => Default.AlwaysReturnPath(address);

    public void AlwaysTo(string address, string? name = null) => Default.AlwaysTo(address, name);
}

/// <summary>Renders mail views: plain views, and Markdown views with their theme inlined, in a locale.</summary>
public sealed partial class MailRenderer(MailOptions options, IServiceProvider services)
{
    /// <summary>Renders a view in a locale (null: the translator's default), as mail views render.</summary>
    public string RenderView(Template view, string? locale)
    {
        ArgumentNullException.ThrowIfNull(view);
        using var state = MailTemplate.Use(State());
        var translator = services.GetService<Translator>();
        var lang = new Lang(translator, locale ?? translator?.Locale ?? "en");
        return LocalizedViews.RenderToString(view, lang);
    }

    /// <summary>Laravel's <c>Markdown::render</c>: the HTML part, with the theme's CSS inlined.</summary>
    public string RenderMarkdownHtml(Template view, string? theme, string? locale)
    {
        if (view is not IMarkdownMailView)
            throw new InvalidOperationException($"{view.GetType().Name} is not a Markdown mail view: a Markdown mail is a view that uses <x-mail::message> (or another <x-mail::> component).");
        var previous = LaraNet.Core.Views.HtmlWriter.SecuredMarkdownEncoding;
        LaraNet.Core.Views.HtmlWriter.SecuredMarkdownEncoding = options.Markdown.SecuredEncoding;
        string html;
        try
        {
            html = RenderView(view, locale).Replace("\\[", "[", StringComparison.Ordinal);
        }
        finally
        {
            LaraNet.Core.Views.HtmlWriter.SecuredMarkdownEncoding = previous;
        }
        return CssInliner.Convert(html, options.Markdown.Css(theme));
    }

    /// <summary>Laravel's <c>Markdown::renderText</c>: the text part, from the view's text twin.</summary>
    public string RenderMarkdownText(Template view, string? locale)
    {
        var markdown = view as IMarkdownMailView
            ?? throw new InvalidOperationException($"{view.GetType().Name} is not a Markdown mail view.");
        var text = RenderView(markdown.CreateTextView(), locale);
        return PhpStrings.HtmlEntityDecode(BlankLines().Replace(text, "\n\n"));
    }

    private MailRenderState State()
    {
        var time = services.GetService<TimeProvider>() ?? TimeProvider.System;
        return new MailRenderState(options.AppName, options.AppUrl, time.GetLocalNow().Year.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [GeneratedRegex("[\r\n]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex BlankLines();
}
