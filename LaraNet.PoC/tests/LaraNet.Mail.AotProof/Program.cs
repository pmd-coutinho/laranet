using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.AotProof;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;

// Exits 0 only when every check passes.
var services = new ServiceCollection();
services.AddQueue(queue => queue.AddSync());
services.AddMail(options =>
{
    options.AppName = "LaraNet AOT";
    options.AppUrl = "http://localhost:8080";
    options.Default = "array";
    options.AddArray("array");
    options.From = new Address("hello@example.com", "LaraNet AOT");
});
services.AddNotifications();
await using var provider = services.BuildServiceProvider();
var mail = provider.GetRequiredService<IMailManager>();
var array = (ArrayTransport)mail.Mailer("array").Transport;

// 1. A Markdown mailable: components, Markdig, the default theme inlined, and a text part.
await mail.To(new Address("ana@example.com", "Ana & Bob")).SendAsync(new ShippedMail(new Shipment(1042, "Ana & Bob", "https://shop.example.com/orders/1042", ["Book <one>", "Pen"])));
var shipped = array.Messages[0].Original;
Check("subject", shipped.Subject == "Order #1042 shipped");
Check("inlined theme", shipped.HtmlBody!.Contains("<a href=\"https://shop.example.com/orders/1042\" class=\"button button-primary\" target=\"_blank\" rel=\"noopener\" style=\"", StringComparison.Ordinal));
Check("table", shipped.HtmlBody.Contains("<td style=\"", StringComparison.Ordinal) && shipped.HtmlBody.Contains("Book &lt;one&gt;", StringComparison.Ordinal));
Check("panel", shipped.HtmlBody.Contains("Delivery takes <strong style=\"", StringComparison.Ordinal) && shipped.HtmlBody.Contains("\">3–5</strong>", StringComparison.Ordinal));
Check("text part", shipped.TextBody!.Contains("View order: https://shop.example.com/orders/1042", StringComparison.Ordinal));
Check("attachment", shipped.Parts.Count == 1 && shipped.Parts[0].FileName == "invoice.txt");
Check("mime", array.Messages[0].Raw.Contains("Content-Type: multipart/mixed", StringComparison.Ordinal));

// 2. A queued mailable: the generated payload round-trips through the sync queue.
var queued = new QueuedNote { Body = "Queued & <safe>" };
queued.Subject("Queued");
await mail.To("bo@example.com").SendAsync(queued);
var note = array.Messages[1].Original;
Check("queued", note.Subject == "Queued" && note.HtmlBody == "<p>Queued &amp; &lt;safe&gt;</p>" && note.To[0].Email == "bo@example.com");

// 3. An on-demand notification through the mail channel (vendor.notifications.email).
await provider.GetRequiredService<INotificationDispatcher>().Route("mail", "guest@example.com").NotifyAsync(new Welcome("Guest"));
var welcome = array.Messages[2].Original;
Check("notification", welcome.Subject == "Welcome" && welcome.HtmlBody!.Contains("Hello Guest!", StringComparison.Ordinal)
    && welcome.TextBody!.Contains("Start: http://localhost:8080/start", StringComparison.Ordinal));

// 4. The browser preview.
var preview = MailPreview.Response(new ShippedMail(new Shipment(7, "Cy", "https://example.com", [])), provider);
Check("preview", preview.StatusCode == 200);

Console.WriteLine("OK: Markdown mailable, queued mailable and mail notification through the array mailer");
return 0;

static void Check(string name, bool ok)
{
    if (ok) return;
    Console.Error.WriteLine("FAILED: " + name);
    Environment.Exit(1);
}

namespace LaraNet.Mail.AotProof
{
    public sealed record Shipment(int OrderId, string Customer, string Url, IReadOnlyList<string> Items);

    public sealed class ShippedMail(Shipment shipment) : Mailable
    {
        public override Envelope? Envelope() => new() { Subject = $"Order #{shipment.OrderId} shipped" };

        public override Content? Content() => new() { Markdown = new Views_Mail_Shipped(shipment) };

        public override IEnumerable<Attachment> Attachments() => [Attachment.FromData("invoice"u8.ToArray(), "invoice.txt").WithMime("text/plain")];
    }

    public sealed class QueuedNote : Mailable, IShouldQueue
    {
        public string Body { get; set; } = string.Empty;

        public override Content? Content() => new() { HtmlString = "<p>" + System.Net.WebUtility.HtmlEncode(Body) + "</p>" };
    }

    public sealed class Welcome(string name) : Notification, IMailNotification
    {
        public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

        public MailMessage ToMail(INotifiable notifiable) => new MailMessage()
            .Subject("Welcome")
            .Greet($"Hello {name}!")
            .Action("Start", "http://localhost:8080/start");
    }
}
