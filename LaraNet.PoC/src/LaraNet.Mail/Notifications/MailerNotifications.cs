using LaraNet.Mail.Transport;
using LaraNet.Notifications;

namespace LaraNet.Mail;

public sealed partial class Mailer
{
    /// <summary>Laravel's <c>MailChannel::send</c> for a <see cref="MailMessage"/>: <c>buildView</c>, then <c>buildMessage</c>.</summary>
    internal Task<SentMessage?> SendNotificationAsync(MailMessage mail, Notification notification, IReadOnlyList<Address> recipients, string? locale, CancellationToken cancellationToken)
    {
        var message = CreateMessage();
        if (mail.FromAddresses.Count > 0)
            message.From(mail.FromAddresses[0]);
        foreach (var replyTo in mail.ReplyToAddresses)
            message.ReplyTo(replyTo);
        foreach (var to in recipients)
            message.To(to);
        foreach (var cc in mail.CcAddresses)
            message.Cc(cc);
        foreach (var bcc in mail.BccAddresses)
            message.Bcc(bcc);
        message.Subject(string.IsNullOrEmpty(mail.SubjectLine) ? Mailable.DefaultSubject(notification.GetType().Name) : mail.SubjectLine);
        foreach (var attachment in mail.Attachments)
            message.Attach(attachment);
        if (mail.PriorityLevel is { } priority)
            message.Priority(priority);
        foreach (var tag in mail.Tags)
            message.Mime.AddHeader("X-Tag", tag);
        foreach (var (key, value) in mail.Metadata)
            message.Mime.AddHeader("X-Metadata-" + key, value);
        foreach (var callback in mail.Callbacks)
            callback(message.Mime);

        string? html;
        string? text;
        using (message.MakeCurrent())
        {
            if (mail.HtmlView is { } view)
            {
                html = Renderer.RenderView(view, locale);
                text = mail.TextView is { } plain ? Renderer.RenderView(plain, locale) : null;
            }
            else
            {
                var markdown = mail.MarkdownView ?? NotificationMailViews.Create(mail);
                html = Renderer.RenderMarkdownHtml(markdown, mail.Theme, locale);
                text = mail.TextView is { } plain ? Renderer.RenderView(plain, locale) : Renderer.RenderMarkdownText(markdown, locale);
            }
        }
        return DeliverAsync(message, html, text, null, cancellationToken);
    }
}
