using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using LaraNet.Tests.Mail;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Testing;

using Mail = LaraNet.Testing.Fakes.Mail;

/// <summary>An older-style mailable with every address, a tag, metadata and both kinds of attachment.</summary>
public sealed class FakeInvoiceMail : Mailable
{
    public int Number { get; set; } = 7;

    public override void Build() => From("billing@example.com", "Billing")
        .Cc("cc@example.com", null)
        .Bcc("audit@example.com", "Audit")
        .ReplyTo("help@example.com", null)
        .Subject($"Invoice {Number}")
        .Tag("billing")
        .Metadata("invoice", Number.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Attach("/srv/invoices/7.pdf", "invoice.pdf", "application/pdf")
        .AttachData(Encoding.UTF8.GetBytes("note"), "note.txt", "text/plain")
        .Html($"<p>Invoice <b>{Number}</b>: Tom &amp; Jerry</p><p>Total</p>");
}

/// <summary>A subclass: Laravel's MailFake matches mailables with instanceof, so it counts as a <see cref="FakeBaseMail"/>.</summary>
public class FakeBaseMail : Mailable
{
    public override Content? Content() => new() { HtmlString = "<p>base</p>" };
}

public sealed class FakeDerivedMail : FakeBaseMail;

/// <summary>A mailable addressed only by its Envelope: Laravel's hasTo reads the envelope too.</summary>
public sealed class FakeEnvelopeMail : Mailable
{
    public override Envelope? Envelope() => new() { To = [new Address("envelope@example.com", "Env")], Cc = [new Address("envelope-cc@example.com")], Subject = "From the envelope" };

    public override Content? Content() => new() { HtmlString = "<p>envelope</p>" };
}

/// <summary>
/// M19 phase 2b: <c>Mail.Fake</c> and the mailable assertions, against Laravel 12's <c>MailFake</c> and
/// <c>Mailable::assert*</c> (illuminate/support and illuminate/mail 12.x): what is recorded, and each assertion's
/// passing case and failure message.
/// </summary>
public sealed class MailFakesM19Tests
{
    private static ServiceProvider Services() => MailTestServices.Build(
        mail => mail.AddArray("second"),
        s => s.AddQueue(q => q.AddSync()));

    private static ArrayTransport Transport(IServiceProvider services, string name = "array")
        => (ArrayTransport)services.GetRequiredService<IMailManager>().Mailer(name).Transport;

    private static OrderShippedModel Order => new(1042, "Ana & Bob", "https://shop.example.com/orders/1042",
        [new OrderItem("Book <one>", 1, "$10.00"), new OrderItem("Pen", 3, "$3.00")], "Thanks for *shopping*!");

    private static string Fails(Action assertion) => Assert.Throws<AssertionFailedException>(assertion).Message;

    // ------------------------------------------------------------------ recording

    [Fact]
    public async Task The_fake_records_sent_and_queued_mailables_and_nothing_reaches_a_transport_or_the_queue()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);

        Assert.Null(await manager.To("ana@example.com").SendAsync(new WelcomeAboard { Name = "Ana" }));
        await manager.Mailer("second").SendNowAsync(new QueuedWelcome { Name = "now" }.To("bob@example.com", null));
        await manager.SendAsync(new QueuedWelcome { Name = "queued" }.To("cy@example.com", null));
        await manager.QueueAsync(new WelcomeAboard { Name = "q" });
        await manager.LaterAsync(TimeSpan.FromMinutes(5), new WelcomeAboard { Name = "later" });
        await services.GetRequiredService<IMailer>().To("dee@example.com").QueueAsync(new WelcomeAboard { Name = "pending" });
        // Raw mail is not a mailable: dropped, as Laravel's MailFake::raw drops it (HtmlAsync and PlainAsync are sent: see
        // FakesReviewPhase2bM19Tests).
        Assert.Null(await manager.RawAsync("raw", m => m.To("raw@example.com")));

        Assert.Empty(Transport(services).Messages);
        Assert.Empty(Transport(services, "second").Messages);

        mail.AssertSent<WelcomeAboard>(m => m.Name == "Ana" && m.HasTo("ana@example.com"));
        mail.AssertSent<QueuedWelcome>(m => m.Name == "now");
        Assert.Equal("second", Assert.Single(mail.Sent<QueuedWelcome>()).MailerName);
        Assert.Equal("array", mail.Sent<WelcomeAboard>().Single().MailerName);
        mail.AssertQueued<QueuedWelcome>(m => m.Name == "queued");
        mail.AssertQueued<WelcomeAboard>(3);
        mail.AssertQueued<WelcomeAboard>("dee@example.com");
        mail.AssertSentCount(2);
        mail.AssertQueuedCount(4);
        mail.AssertOutgoingCount(6);
        Assert.True(mail.HasSent<WelcomeAboard>());
        Assert.True(mail.HasQueued<QueuedWelcome>());
        Assert.False(mail.HasSent<FakeInvoiceMail>());
        Assert.Same(manager, mail.Manager);
    }

    [Fact]
    public async Task A_mailer_resolved_before_the_fake_is_faked_and_mailable_send_records_as_sent()
    {
        await using var services = Services();
        // Resolved before the fake, as an app service holds it: the seam is on the manager, so it records too.
        var mailer = services.GetRequiredService<IMailer>();
        using var mail = Mail.Fake(services);
        await mailer.To("early@example.com").SendAsync(new WelcomeAboard { Name = "early" });
        // Laravel's Mailable::send hands the fake a view, which it drops; LaraNet records it as sent (a documented difference).
        await new WelcomeAboard { Name = "self" }.To("self@example.com", null).SendAsync(mailer);

        mail.AssertSent<WelcomeAboard>("early@example.com");
        mail.AssertSent<WelcomeAboard>(m => m.Name == "self");
        Assert.Empty(Transport(services).Messages);
    }

    [Fact]
    public async Task Mailables_are_matched_with_instanceof_so_a_subclass_counts()
    {
        await using var services = Services();
        using var mail = Mail.Fake(services);
        await services.GetRequiredService<IMailManager>().SendAsync(new FakeDerivedMail());

        mail.AssertSent<FakeBaseMail>();
        mail.AssertSent<FakeDerivedMail>(1);
        mail.AssertSent<Mailable>(1);
        Assert.Single(mail.Sent<FakeBaseMail>());
    }

    [Fact]
    public async Task An_address_assertion_reads_the_envelopes_recipients_without_sending()
    {
        await using var services = Services();
        using var mail = Mail.Fake(services);
        await services.GetRequiredService<IMailManager>().SendAsync(new FakeEnvelopeMail());

        mail.AssertSent<FakeEnvelopeMail>("envelope@example.com");
        mail.AssertSent<FakeEnvelopeMail>(m => m.HasTo("envelope@example.com", "Env") && m.HasCc("envelope-cc@example.com"));
        mail.AssertNotSent<FakeEnvelopeMail>("other@example.com");
    }

    [Fact]
    public async Task A_notifications_mail_is_dropped_under_the_mail_fake_as_in_laravel()
    {
        await using var services = MailTestServices.Build(more: s => s.AddNotifications());
        using var mail = Mail.Fake(services);
        await services.GetRequiredService<INotificationDispatcher>().SendAsync(new TestUser(1, "Ana", "ana@example.com"), new PostPublishedNotice("First", "https://example.com/p/1"));

        mail.AssertNothingOutgoing();
        Assert.Empty(Transport(services).Messages);
    }

    [Fact]
    public async Task A_queued_after_commit_mailable_is_recorded_at_once()
    {
        await using var services = Services();
        using var mail = Mail.Fake(services);
        await services.GetRequiredService<IMailManager>().SendAsync(new QueuedWelcome { Name = "after" }.AfterCommit());

        mail.AssertQueued<QueuedWelcome>(m => m.QueueAfterCommit == true);
        mail.AssertNothingSent();
    }

    // ------------------------------------------------------------------ the sent family

    [Fact]
    public async Task The_sent_assertions_fail_with_laravels_messages()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);
        mail.AssertNothingSent();
        mail.AssertNotSent<WelcomeAboard>();
        mail.AssertSentCount(0);
        mail.AssertSentTimes<WelcomeAboard>(0);

        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was not sent.", Fails(() => mail.AssertSent<WelcomeAboard>()));
        await manager.To("ana@example.com").SendAsync(new WelcomeAboard { Name = "Ana" });
        await manager.To("bob@example.com").SendAsync(new WelcomeAboard { Name = "Bob" });

        mail.AssertSent<WelcomeAboard>();
        mail.AssertSent<WelcomeAboard>(["ana@example.com", "bob@example.com"]);
        mail.AssertSentTimes<WelcomeAboard>(2);
        mail.AssertNotSent<WelcomeAboard>(m => m.Name == "Cy");
        mail.AssertNotSent<WelcomeAboard>("cy@example.com");
        mail.AssertSentCount(2);

        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was not sent.", Fails(() => mail.AssertSent<WelcomeAboard>(m => m.Name == "Cy")));
        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was not sent to address [cy@example.com].",
            Fails(() => mail.AssertSent<WelcomeAboard>(["ana@example.com", "cy@example.com"])));
        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent 2 times instead of 1 time.", Fails(() => mail.AssertSent<WelcomeAboard>(1)));
        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent 2 times instead of 3 times.", Fails(() => mail.AssertSentTimes<WelcomeAboard>(3)));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent.", Fails(() => mail.AssertNotSent<WelcomeAboard>(m => m.Name == "Bob")));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent to address [bob@example.com].", Fails(() => mail.AssertNotSent<WelcomeAboard>("bob@example.com")));
        Assert.Equal("The total number of mailables sent was 2 instead of 3.", Fails(() => mail.AssertSentCount(3)));
        Assert.Equal("The following mailables were sent unexpectedly:\n\n- LaraNet.Tests.Mail.WelcomeAboard\n- LaraNet.Tests.Mail.WelcomeAboard\n", Fails(mail.AssertNothingSent));

        // With something queued, a failed assertSent suggests assertQueued().
        await manager.QueueAsync(new FakeInvoiceMail());
        Assert.Equal("The expected [LaraNet.Tests.Testing.FakeInvoiceMail] mailable was not sent. Did you mean to use assertQueued() instead?", Fails(() => mail.AssertSent<FakeInvoiceMail>()));
        Assert.Equal("The expected [LaraNet.Tests.Testing.FakeInvoiceMail] mailable was not sent to address [x@example.com]. Did you mean to use assertQueued() instead?",
            Fails(() => mail.AssertSent<FakeInvoiceMail>("x@example.com")));
    }

    // ------------------------------------------------------------------ the queued family

    [Fact]
    public async Task The_queued_assertions_fail_with_laravels_messages()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);
        mail.AssertNothingQueued();
        mail.AssertQueuedCount(0);

        Assert.Equal("The expected [LaraNet.Tests.Mail.QueuedWelcome] mailable was not queued.", Fails(() => mail.AssertQueued<QueuedWelcome>()));
        await manager.To("ana@example.com").SendAsync(new QueuedWelcome { Name = "Ana" });

        mail.AssertQueued<QueuedWelcome>();
        mail.AssertQueued<QueuedWelcome>("ana@example.com");
        mail.AssertQueuedTimes<QueuedWelcome>();
        mail.AssertNotQueued<QueuedWelcome>(m => m.Name == "Bob");
        mail.AssertNotQueued<QueuedWelcome>(["bob@example.com"]);
        mail.AssertNotQueued<WelcomeAboard>();

        Assert.Equal("The expected [LaraNet.Tests.Mail.QueuedWelcome] mailable was not queued.", Fails(() => mail.AssertQueued<QueuedWelcome>(m => m.Name == "Bob")));
        Assert.Equal("The expected [LaraNet.Tests.Mail.QueuedWelcome] mailable was not queued to address [bob@example.com].", Fails(() => mail.AssertQueued<QueuedWelcome>("bob@example.com")));
        Assert.Equal("The expected [LaraNet.Tests.Mail.QueuedWelcome] mailable was queued 1 time instead of 2 times.", Fails(() => mail.AssertQueued<QueuedWelcome>(2)));
        Assert.Equal("The expected [LaraNet.Tests.Mail.QueuedWelcome] mailable was queued 1 time instead of 0 times.", Fails(() => mail.AssertQueuedTimes<QueuedWelcome>(0)));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.QueuedWelcome] mailable was queued.", Fails(() => mail.AssertNotQueued<QueuedWelcome>()));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.QueuedWelcome] mailable was queued to address [ana@example.com].", Fails(() => mail.AssertNotQueued<QueuedWelcome>("ana@example.com")));
        Assert.Equal("The total number of mailables queued was 1 instead of 2.", Fails(() => mail.AssertQueuedCount(2)));
        Assert.Equal("The following mailables were queued unexpectedly:\n\n- LaraNet.Tests.Mail.QueuedWelcome\n", Fails(mail.AssertNothingQueued));
        mail.AssertNothingSent();
    }

    // ------------------------------------------------------------------ the outgoing family

    [Fact]
    public async Task The_outgoing_assertions_cover_sent_and_queued()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);
        mail.AssertNothingOutgoing();
        mail.AssertOutgoingCount(0);
        mail.AssertNotOutgoing<WelcomeAboard>();

        await manager.QueueAsync(new WelcomeAboard { Name = "q" });
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was queued.", Fails(() => mail.AssertNotOutgoing<WelcomeAboard>()));
        Assert.Equal("The following mailables were queued unexpectedly:\n\n- LaraNet.Tests.Mail.WelcomeAboard\n", Fails(mail.AssertNothingOutgoing));
        mail.AssertNotOutgoing<WelcomeAboard>(m => m.Name == "s");

        await manager.SendAsync(new WelcomeAboard { Name = "s" });
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent.", Fails(() => mail.AssertNotOutgoing<WelcomeAboard>(m => m.Name == "s")));
        Assert.Equal("The following mailables were sent unexpectedly:\n\n- LaraNet.Tests.Mail.WelcomeAboard\n", Fails(mail.AssertNothingOutgoing));
        mail.AssertOutgoingCount(2);
        Assert.Equal("The total number of outgoing mailables was 2 instead of 1.", Fails(() => mail.AssertOutgoingCount(1)));
    }

    // ------------------------------------------------------------------ the mailable assertions

    [Fact]
    public void The_address_assertions_pass_and_fail_with_laravels_messages()
    {
        var invoice = new FakeInvoiceMail().To("ana@example.com", "Ana");
        invoice.AssertFrom("billing@example.com").AssertFrom("billing@example.com", "Billing")
            .AssertTo("ana@example.com").AssertHasTo("ana@example.com", "Ana")
            .AssertHasCc("cc@example.com").AssertHasBcc("audit@example.com", "Audit").AssertHasReplyTo("help@example.com");

        Assert.Equal("Email was not from expected address.\nExpected: [x@example.com (X)]\nActual: [billing@example.com (Billing)]", Fails(() => invoice.AssertFrom("x@example.com", "X")));
        Assert.Equal("Did not see expected recipient in email 'to' recipients.\nExpected: [bob@example.com]\nActual: [ana@example.com (Ana)]", Fails(() => invoice.AssertTo("bob@example.com")));
        Assert.Equal("Did not see expected recipient in email 'to' recipients.\nExpected: [ana@example.com (Bob)]\nActual: [ana@example.com (Ana)]", Fails(() => invoice.AssertHasTo("ana@example.com", "Bob")));
        Assert.Equal("Did not see expected recipient in email 'cc' recipients.\nExpected: [x@example.com]\nActual: [cc@example.com]", Fails(() => invoice.AssertHasCc("x@example.com")));
        Assert.Equal("Did not see expected recipient in email 'bcc' recipients.\nExpected: [x@example.com]\nActual: [audit@example.com (Audit)]", Fails(() => invoice.AssertHasBcc("x@example.com")));
        Assert.Equal("Did not see expected address as email 'reply to' recipient.\nExpected: [x@example.com]\nActual: [help@example.com]", Fails(() => invoice.AssertHasReplyTo("x@example.com")));
        Assert.Equal("Did not see expected recipient in email 'cc' recipients.\nExpected: [x@example.com]\nActual: [none]", Fails(() => new WelcomeAboard().AssertHasCc("x@example.com")));
    }

    [Fact]
    public void The_envelope_assertions_pass_and_fail_with_laravels_messages()
    {
        var shipped = new OrderShipped(Order);
        shipped.AssertHasSubject("Order #1042 shipped").AssertHasTag("shipment").AssertHasMetadata("order_id", "1042");
        new FakeInvoiceMail().AssertHasSubject("Invoice 7").AssertHasTag("billing").AssertHasMetadata("invoice", "7");

        Assert.Equal("Email subject does not match expected value.\nExpected: [Other]\nActual: [Order #1042 shipped]", Fails(() => shipped.AssertHasSubject("Other")));
        Assert.Equal("Email subject does not match expected value.\nExpected: [Other]\nActual: [Welcome Aboard]", Fails(() => new WelcomeAboard().AssertHasSubject("Other")));
        // Laravel lists the prepared tags and the envelope's again.
        Assert.Equal("Did not see expected tag in email tags.\nExpected: [other]\nActual: [shipment, shipment]", Fails(() => shipped.AssertHasTag("other")));
        Assert.Equal("Did not see expected tag in email tags.\nExpected: [other]\nActual: [none]", Fails(() => new WelcomeAboard().AssertHasTag("other")));
        Assert.Equal("Email metadata does not match expected value.\nExpected: [order_id] => [1]\nActual: [order_id] => [1042]", Fails(() => shipped.AssertHasMetadata("order_id", "1")));
        Assert.Equal("Email metadata does not match expected value.\nExpected: [nope] => [1]\nActual: key [nope] not found", Fails(() => shipped.AssertHasMetadata("nope", "1")));
    }

    [Fact]
    public void The_attachment_assertions_pass_and_fail_with_laravels_message()
    {
        var invoice = new FakeInvoiceMail();
        invoice.AssertHasAttachment("/srv/invoices/7.pdf", "invoice.pdf", "application/pdf")
            .AssertHasAttachment(Attachment.FromPath("/srv/invoices/7.pdf").As("invoice.pdf").WithMime("application/pdf"))
            .AssertHasAttachedData("note", "note.txt", "text/plain")
            .AssertHasAttachedData(Encoding.UTF8.GetBytes("note"), "note.txt", "text/plain");
        new OrderShipped(Order).AssertHasAttachedData("invoice", "invoice.txt", "text/plain");

        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachment("/srv/invoices/8.pdf", "invoice.pdf", "application/pdf")));
        // Laravel compares the options exactly: without the name and type given at attach time, it is not found.
        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachment("/srv/invoices/7.pdf")));
        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachment(Attachment.FromPath("/srv/invoices/7.pdf").As("other.pdf"))));
        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachedData("other", "note.txt", "text/plain")));
        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachedData("note", "other.txt", "text/plain")));
    }

    [Fact]
    public async Task The_body_assertions_render_once_and_fail_with_laravels_messages()
    {
        await using var services = Services();
        var shipped = new OrderShipped(Order);
        shipped.AssertSeeInHtml(services, "Ana & Bob")
            .AssertSeeInHtml(services, "Ana &amp; Bob", escape: false)
            .AssertDontSeeInHtml(services, "Carol")
            .AssertDontSeeInHtml(services, "Ana & Bob", escape: false)
            .AssertSeeInOrderInHtml(services, ["Order #1042 shipped", "Book <one>", "Pen"])
            .AssertSeeInText(services, "Hello Ana & Bob, your order is on its way.")
            .AssertDontSeeInText(services, "<table")
            .AssertSeeInOrderInText(services, ["# Order #1042 shipped", "View order", "Thanks,"]);

        Assert.Equal("Did not see expected text [Carol &amp; Dan] within email body.", Fails(() => shipped.AssertSeeInHtml(services, "Carol & Dan")));
        Assert.Equal("Saw unexpected text [Ana &amp; Bob] within email body.", Fails(() => shipped.AssertDontSeeInHtml(services, "Ana & Bob")));
        Assert.Equal("Did not see expected text [Carol] within text email body.", Fails(() => shipped.AssertSeeInText(services, "Carol")));
        Assert.Equal("Saw unexpected text [Ana & Bob] within text email body.", Fails(() => shipped.AssertDontSeeInText(services, "Ana & Bob")));
        var inOrder = Fails(() => shipped.AssertSeeInOrderInHtml(services, ["Pen", "Book <one>"]));
        Assert.StartsWith("Failed asserting that '<!DOCTYPE", inOrder);
        Assert.EndsWith("' contains \"Book &lt;one&gt;\" in specified order.", inOrder);
        Assert.EndsWith("' contains \"View order\" in specified order.", Fails(() => shipped.AssertSeeInOrderInText(services, ["Thanks,", "View order"])));

        // An HTML-only mailable has an empty text body, as in Laravel.
        var invoice = new FakeInvoiceMail();
        invoice.AssertSeeInHtml(services, "Invoice <b>7</b>", escape: false).AssertDontSeeInText(services, "Invoice");
        Assert.Equal("Did not see expected text [Invoice] within text email body.", Fails(() => invoice.AssertSeeInText(services, "Invoice")));
    }

    // ------------------------------------------------------------------ disposal and shared applications

    [Fact]
    public async Task Disposing_the_fake_sends_again_and_nested_fakes_unwind_in_any_order()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        var outer = Mail.Fake(services);
        var inner = Mail.Fake(services);
        await manager.SendAsync(new WelcomeAboard { Name = "inner" });
        outer.Dispose();
        await manager.SendAsync(new WelcomeAboard { Name = "still inner" });
        inner.Dispose();
        await manager.To("real@example.com").SendAsync(new WelcomeAboard { Name = "real" });

        inner.AssertSentCount(2);
        outer.AssertNothingSent();
        Assert.Single(Transport(services).Messages);
    }

    [Fact]
    public async Task A_testapplication_disposes_its_fakes_and_refuses_a_second_ones_on_a_shared_application()
    {
        await using var shared = Application.Configure()
            .WithServices(s => MailTestServicesInto(s))
            .Build();
        var manager = shared.Services.GetRequiredService<IMailManager>();

        await using (var first = TestApplication.For(shared))
        {
            Mail.Fake(first);
            LaraNet.Testing.Fakes.Notification.Fake(first);
            await manager.SendAsync(new WelcomeAboard { Name = "faked" });
            new FakeInvoiceMail().AssertSeeInHtml(first, "Tom &amp; Jerry", escape: false).AssertDontSeeInHtml(first, "Tom & Jerry", escape: false);
            await using var second = TestApplication.For(shared);
            var error = Assert.Throws<InvalidOperationException>(() => Mail.Fake(second));
            Assert.StartsWith("Mail.Fake: this application already has a live Mail fake from another TestApplication.", error.Message);
            error = Assert.Throws<InvalidOperationException>(() => LaraNet.Testing.Fakes.Notification.Fake(second));
            Assert.StartsWith("Notification.Fake: this application already has a live Notification fake from another TestApplication.", error.Message);
        }
        Assert.Empty(Transport(shared.Services).Messages);

        await using (var next = TestApplication.For(shared))
        {
            await manager.To("real@example.com").SendAsync(new WelcomeAboard { Name = "real" });
            await shared.Services.GetRequiredService<INotificationDispatcher>().SendAsync(new TestUser(1, "Ana", "ana@example.com"), new PostPublishedNotice("First", "https://example.com/p/1"));
        }
        Assert.Equal(2, Transport(shared.Services).Messages.Count);
    }

    private static void MailTestServicesInto(IServiceCollection services)
    {
        services.AddMail(options =>
        {
            options.Default = "array";
            options.AddArray("array");
            options.From = new Address("hello@example.com");
        });
        services.AddNotifications();
    }
}
