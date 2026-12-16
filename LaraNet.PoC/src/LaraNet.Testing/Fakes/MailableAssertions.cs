using System.Runtime.CompilerServices;
using LaraNet.Core.Views;
using LaraNet.Mail;
using LaraNet.Mail.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Testing.Fakes;

/// <summary>
/// Laravel's assertions on a mailable instance (<c>$mailable-&gt;assertSeeInHtml(...)</c> and the rest), with Laravel's
/// failure messages. Each one first prepares the mailable as Laravel's <c>renderForAssertions</c> does (runs
/// <c>Build</c> and copies <c>Envelope</c>, <c>Content</c> and <c>Attachments</c> into it); the body assertions also
/// render it, once, with the application's mail views and translator, so they take the application
/// (<see cref="TestApplication"/> or its services), where Laravel uses its global container.
/// </summary>
public static class MailableAssertions
{
    private static readonly ConditionalWeakTable<Mailable, Rendered> s_rendered = new();

    private sealed record Rendered(string Html, string Text);

    // ------------------------------------------------------------------ addresses

    /// <summary><c>assertFrom($address, $name)</c>.</summary>
    public static TMailable AssertFrom<TMailable>(this TMailable mailable, string address, string? name = null) where TMailable : Mailable
    {
        Prepare(mailable);
        Check.That(mailable.HasFrom(address, name),
            $"Email was not from expected address.\nExpected: [{Expected(address, name)}]\nActual: [{Actual(mailable.FromAddresses)}]");
        return mailable;
    }

    /// <summary><c>assertTo($address, $name)</c>.</summary>
    public static TMailable AssertTo<TMailable>(this TMailable mailable, string address, string? name = null) where TMailable : Mailable
    {
        Prepare(mailable);
        Check.That(mailable.HasTo(address, name),
            $"Did not see expected recipient in email 'to' recipients.\nExpected: [{Expected(address, name)}]\nActual: [{Actual(mailable.ToAddresses)}]");
        return mailable;
    }

    /// <summary><c>assertHasTo($address, $name)</c>: the same as <see cref="AssertTo{TMailable}"/>.</summary>
    public static TMailable AssertHasTo<TMailable>(this TMailable mailable, string address, string? name = null) where TMailable : Mailable
        => mailable.AssertTo(address, name);

    /// <summary><c>assertHasCc($address, $name)</c>.</summary>
    public static TMailable AssertHasCc<TMailable>(this TMailable mailable, string address, string? name = null) where TMailable : Mailable
    {
        Prepare(mailable);
        Check.That(mailable.HasCc(address, name),
            $"Did not see expected recipient in email 'cc' recipients.\nExpected: [{Expected(address, name)}]\nActual: [{Actual(mailable.CcAddresses)}]");
        return mailable;
    }

    /// <summary><c>assertHasBcc($address, $name)</c>.</summary>
    public static TMailable AssertHasBcc<TMailable>(this TMailable mailable, string address, string? name = null) where TMailable : Mailable
    {
        Prepare(mailable);
        Check.That(mailable.HasBcc(address, name),
            $"Did not see expected recipient in email 'bcc' recipients.\nExpected: [{Expected(address, name)}]\nActual: [{Actual(mailable.BccAddresses)}]");
        return mailable;
    }

    /// <summary><c>assertHasReplyTo($address, $name)</c>.</summary>
    public static TMailable AssertHasReplyTo<TMailable>(this TMailable mailable, string address, string? name = null) where TMailable : Mailable
    {
        Prepare(mailable);
        Check.That(mailable.HasReplyTo(address, name),
            $"Did not see expected address as email 'reply to' recipient.\nExpected: [{Expected(address, name)}]\nActual: [{Actual(mailable.ReplyToAddresses)}]");
        return mailable;
    }

    // ------------------------------------------------------------------ envelope

    /// <summary><c>assertHasSubject($subject)</c>.</summary>
    public static TMailable AssertHasSubject<TMailable>(this TMailable mailable, string subject) where TMailable : Mailable
    {
        Prepare(mailable);
        var actual = NonEmpty(mailable.SubjectLine) ?? NonEmpty(mailable.Envelope()?.Subject) ?? Mailable.DefaultSubject(mailable.GetType().Name);
        Check.That(mailable.HasSubject(subject), $"Email subject does not match expected value.\nExpected: [{subject}]\nActual: [{actual}]");
        return mailable;
    }

    /// <summary><c>assertHasTag($tag)</c>.</summary>
    public static TMailable AssertHasTag<TMailable>(this TMailable mailable, string tag) where TMailable : Mailable
    {
        Prepare(mailable);
        // Laravel lists the mailable's tags and then the envelope's (after preparing, so the envelope's appear twice).
        string[] tags = [.. mailable.Tags, .. mailable.Envelope()?.Tags ?? []];
        Check.That(mailable.HasTag(tag),
            $"Did not see expected tag in email tags.\nExpected: [{tag}]\nActual: [{(tags.Length == 0 ? "none" : string.Join(", ", tags))}]");
        return mailable;
    }

    /// <summary><c>assertHasMetadata($key, $value)</c>.</summary>
    public static TMailable AssertHasMetadata<TMailable>(this TMailable mailable, string key, string value) where TMailable : Mailable
    {
        Prepare(mailable);
        var metadata = new Dictionary<string, string>(mailable.MetadataValues, StringComparer.Ordinal);
        foreach (var (k, v) in mailable.Envelope()?.Metadata ?? new Dictionary<string, string>())
            metadata[k] = v;
        var actual = metadata.TryGetValue(key, out var found) ? $"[{key}] => [{found}]" : $"key [{key}] not found";
        Check.That(mailable.HasMetadata(key, value), $"Email metadata does not match expected value.\nExpected: [{key}] => [{value}]\nActual: {actual}");
        return mailable;
    }

    // ------------------------------------------------------------------ attachments

    /// <summary>
    /// <c>assertHasAttachment($path, ['as' =&gt; ..., 'mime' =&gt; ...])</c>: a file attachment with this path, and with
    /// exactly this name and MIME type (null: none given), as Laravel compares the options.
    /// </summary>
    public static TMailable AssertHasAttachment<TMailable>(this TMailable mailable, string path, string? name = null, string? mime = null) where TMailable : Mailable
    {
        Prepare(mailable);
        Check.That(mailable.AttachmentList.Any(a => a.Path == path && a.Name == name && a.Mime == mime), "Did not find the expected attachment.");
        return mailable;
    }

    /// <summary><c>assertHasAttachment(Attachment $attachment)</c>: an equivalent attachment (Laravel's <c>isEquivalent</c>).</summary>
    public static TMailable AssertHasAttachment<TMailable>(this TMailable mailable, Attachment attachment) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(attachment);
        Prepare(mailable);
        Check.That(mailable.AttachmentList.Any(a => a.IsEquivalent(attachment)), "Did not find the expected attachment.");
        return mailable;
    }

    /// <summary><c>assertHasAttachedData($data, $name, ['mime' =&gt; ...])</c>: raw data attached under <paramref name="name"/>.</summary>
    public static TMailable AssertHasAttachedData<TMailable>(this TMailable mailable, byte[] data, string name, string? mime = null) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(data);
        Prepare(mailable);
        Check.That(mailable.AttachmentList.Any(a => a.Path is null && a.Data is { } bytes && a.Name == name && a.Mime == mime && bytes().Span.SequenceEqual(data)),
            "Did not find the expected attachment.");
        return mailable;
    }

    /// <summary><c>assertHasAttachedData($data, $name)</c> for text data (UTF-8).</summary>
    public static TMailable AssertHasAttachedData<TMailable>(this TMailable mailable, string data, string name, string? mime = null) where TMailable : Mailable
        => mailable.AssertHasAttachedData(System.Text.Encoding.UTF8.GetBytes(data ?? throw new ArgumentNullException(nameof(data))), name, mime);

    // ------------------------------------------------------------------ bodies

    /// <summary><c>assertSeeInHtml($string, $escape)</c>: the HTML body contains the text (HTML-encoded first unless <paramref name="escape"/> is false).</summary>
    public static TMailable AssertSeeInHtml<TMailable>(this TMailable mailable, TestApplication app, string value, bool escape = true) where TMailable : Mailable
        => mailable.AssertSeeInHtml(Services(app), value, escape);

    /// <inheritdoc cref="AssertSeeInHtml{TMailable}(TMailable, TestApplication, string, bool)"/>
    public static TMailable AssertSeeInHtml<TMailable>(this TMailable mailable, IServiceProvider services, string value, bool escape = true) where TMailable : Mailable
    {
        var needle = escape ? HtmlWriter.Encode(value) : value;
        Check.That(Render(mailable, services).Html.Contains(needle, StringComparison.Ordinal), $"Did not see expected text [{needle}] within email body.");
        return mailable;
    }

    /// <summary><c>assertDontSeeInHtml($string, $escape)</c>.</summary>
    public static TMailable AssertDontSeeInHtml<TMailable>(this TMailable mailable, TestApplication app, string value, bool escape = true) where TMailable : Mailable
        => mailable.AssertDontSeeInHtml(Services(app), value, escape);

    /// <inheritdoc cref="AssertDontSeeInHtml{TMailable}(TMailable, TestApplication, string, bool)"/>
    public static TMailable AssertDontSeeInHtml<TMailable>(this TMailable mailable, IServiceProvider services, string value, bool escape = true) where TMailable : Mailable
    {
        var needle = escape ? HtmlWriter.Encode(value) : value;
        Check.That(!Render(mailable, services).Html.Contains(needle, StringComparison.Ordinal), $"Saw unexpected text [{needle}] within email body.");
        return mailable;
    }

    /// <summary><c>assertSeeInOrderInHtml($strings, $escape)</c>.</summary>
    public static TMailable AssertSeeInOrderInHtml<TMailable>(this TMailable mailable, TestApplication app, IEnumerable<string> values, bool escape = true) where TMailable : Mailable
        => mailable.AssertSeeInOrderInHtml(Services(app), values, escape);

    /// <inheritdoc cref="AssertSeeInOrderInHtml{TMailable}(TMailable, TestApplication, IEnumerable{string}, bool)"/>
    public static TMailable AssertSeeInOrderInHtml<TMailable>(this TMailable mailable, IServiceProvider services, IEnumerable<string> values, bool escape = true) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(values);
        SeeInOrder(Render(mailable, services).Html, values.Select(v => escape ? HtmlWriter.Encode(v) : v));
        return mailable;
    }

    /// <summary><c>assertSeeInText($string)</c>: the text body contains the text.</summary>
    public static TMailable AssertSeeInText<TMailable>(this TMailable mailable, TestApplication app, string value) where TMailable : Mailable
        => mailable.AssertSeeInText(Services(app), value);

    /// <inheritdoc cref="AssertSeeInText{TMailable}(TMailable, TestApplication, string)"/>
    public static TMailable AssertSeeInText<TMailable>(this TMailable mailable, IServiceProvider services, string value) where TMailable : Mailable
    {
        Check.That(Render(mailable, services).Text.Contains(value, StringComparison.Ordinal), $"Did not see expected text [{value}] within text email body.");
        return mailable;
    }

    /// <summary><c>assertDontSeeInText($string)</c>.</summary>
    public static TMailable AssertDontSeeInText<TMailable>(this TMailable mailable, TestApplication app, string value) where TMailable : Mailable
        => mailable.AssertDontSeeInText(Services(app), value);

    /// <inheritdoc cref="AssertDontSeeInText{TMailable}(TMailable, TestApplication, string)"/>
    public static TMailable AssertDontSeeInText<TMailable>(this TMailable mailable, IServiceProvider services, string value) where TMailable : Mailable
    {
        Check.That(!Render(mailable, services).Text.Contains(value, StringComparison.Ordinal), $"Saw unexpected text [{value}] within text email body.");
        return mailable;
    }

    /// <summary><c>assertSeeInOrderInText($strings)</c>.</summary>
    public static TMailable AssertSeeInOrderInText<TMailable>(this TMailable mailable, TestApplication app, IEnumerable<string> values) where TMailable : Mailable
        => mailable.AssertSeeInOrderInText(Services(app), values);

    /// <inheritdoc cref="AssertSeeInOrderInText{TMailable}(TMailable, TestApplication, IEnumerable{string})"/>
    public static TMailable AssertSeeInOrderInText<TMailable>(this TMailable mailable, IServiceProvider services, IEnumerable<string> values) where TMailable : Mailable
    {
        ArgumentNullException.ThrowIfNull(values);
        SeeInOrder(Render(mailable, services).Text, values);
        return mailable;
    }

    // ------------------------------------------------------------------ helpers

    private static void Prepare(Mailable mailable)
        => (mailable ?? throw new ArgumentNullException(nameof(mailable))).Prepare();

    // Laravel's renderForAssertions: rendered once, in the mailable's locale, by the mailer it names.
    private static Rendered Render(Mailable mailable, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(mailable);
        ArgumentNullException.ThrowIfNull(services);
        if (s_rendered.TryGetValue(mailable, out var rendered))
            return rendered;
        var manager = services.GetService<IMailManager>()
            ?? throw new InvalidOperationException("Rendering a mailable needs the application's mail manager: call services.AddMail(...).");
        var prepared = mailable.Prepare();
        var mailer = (Mailer)manager.Mailer(mailable.MailerName);
        var (html, text) = mailer.RenderBody(prepared, new Message());
        // Laravel renders the "HTML" with Mailer::render($view ?: $plain), so a text-only mailable's text stands in for it.
        rendered = new Rendered(html ?? text ?? string.Empty, text ?? string.Empty);
        s_rendered.AddOrUpdate(mailable, rendered);
        return rendered;
    }

    // Laravel's SeeInOrder constraint: entities decoded on both sides, and the values PHP's empty() is true for skipped
    // (an empty string and "0").
    private static void SeeInOrder(string content, IEnumerable<string> values)
    {
        var decoded = PhpStrings.HtmlEntityDecode(content);
        var position = 0;
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value) || value == "0")
                continue;
            var needle = PhpStrings.HtmlEntityDecode(value);
            var found = decoded.IndexOf(needle, position, StringComparison.Ordinal);
            Check.That(found >= 0, $"Failed asserting that '{content}' contains \"{value}\" in specified order.");
            position = found + needle.Length;
        }
    }

    private static string Expected(string address, string? name)
        => string.IsNullOrWhiteSpace(name) ? address : $"{address} ({name})";

    private static string Actual(IReadOnlyList<Address> recipients)
        => recipients.Count == 0 ? "none" : string.Join(", ", recipients.Select(r => string.IsNullOrEmpty(r.Name) ? r.Email : $"{r.Email} ({r.Name})"));

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static IServiceProvider Services(TestApplication app) => (app ?? throw new ArgumentNullException(nameof(app))).Services;
}
