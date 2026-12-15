using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Mime;
using LaraNet.Mail.Transport;

namespace LaraNet.Mail.WorkerHost;

/// <summary>A queued Markdown mailable; its subject carries the test's marker and its number.</summary>
public sealed class ReceiptMail : Mailable, IShouldQueue
{
    public string Marker { get; set; } = string.Empty;

    public int Index { get; set; }

    public string ReceiptUrl => "https://example.com/receipts/" + Index;

    public override int? Tries => 5;

    public override Envelope? Envelope() => new() { Subject = $"Receipt {Index} {Marker}" };

    public override Content? Content() => new() { Markdown = new LaraNet.Mail.WorkerHost.Views_Mail_Receipt(this) };
}

/// <summary>Sends through SMTP, then, on the first attempt, kills its own process (SIGKILL) before the job is deleted.</summary>
public sealed class CrashAfterSendTransport(ITransport inner) : ITransport
{
    public async Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default)
    {
        var sent = await inner.SendAsync(message, envelope, cancellationToken).ConfigureAwait(false);
        Console.WriteLine("sent " + message.Subject);
        Console.Out.Flush();
        System.Diagnostics.Process.GetCurrentProcess().Kill();
        return sent;
    }
}
