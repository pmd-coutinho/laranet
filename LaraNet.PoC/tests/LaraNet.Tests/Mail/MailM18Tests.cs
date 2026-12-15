using System.Text;
using LaraNet.Core.Events;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Mime;
using LaraNet.Mail.Transport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>A Markdown mailable in the current style: Envelope and Content.</summary>
public sealed class OrderShipped(OrderShippedModel order) : Mailable
{
    public OrderShippedModel Order { get; } = order;

    public override Envelope? Envelope() => new() { Subject = $"Order #{Order.OrderId} shipped", Tags = ["shipment"], Metadata = new Dictionary<string, string> { ["order_id"] = Order.OrderId.ToString(System.Globalization.CultureInfo.InvariantCulture) } };

    public override Content? Content() => new() { Markdown = new LaraNet.Tests.Views_Mail_OrderShipped(Order) };

    public override IEnumerable<Attachment> Attachments() => [Attachment.FromData(Encoding.UTF8.GetBytes("invoice"), "invoice.txt").WithMime("text/plain")];
}

/// <summary>The older style: Build() with the fluent methods; no subject, so Laravel's default from the class name.</summary>
public sealed class WelcomeAboard : Mailable
{
    public string Name { get; set; } = string.Empty;

    public override void Build() => Html($"<p>Welcome, {Name}</p>").Priority(1);
}

/// <summary>A queued mailable: its Name property and the fluent state travel in the payload.</summary>
public sealed class QueuedWelcome : Mailable, IShouldQueue
{
    public string Name { get; set; } = string.Empty;

    public static int Failures;

    public override Content? Content() => new() { HtmlString = $"<p>Hi {Name}</p>" };

    public override void Failed(Exception exception) => Interlocked.Increment(ref Failures);
}

public sealed class MailM18Tests
{
    private static OrderShippedModel Order => new(1042, "Ana & Bob", "https://shop.example.com/orders/1042",
        [new OrderItem("Book <one>", 1, "$10.00"), new OrderItem("Pen", 3, "$3.00")], "Thanks for *shopping*!");

    private static ArrayTransport ArrayOf(IServiceProvider services, string name = "array")
        => (ArrayTransport)services.GetRequiredService<IMailManager>().Mailer(name).Transport;

    [Fact]
    public async Task A_markdown_mailable_is_sent_with_html_text_and_attachment()
    {
        using var services = MailTestServices.Build();
        var mail = services.GetRequiredService<IMailManager>();
        var sent = await mail.To(new Address("ana@example.com", "Ana")).SendAsync(new OrderShipped(Order));

        Assert.NotNull(sent);
        var message = Assert.Single(ArrayOf(services).Messages).Original;
        Assert.Equal("Order #1042 shipped", message.Subject);
        Assert.Equal("hello@example.com", message.From[0].Email);
        Assert.Equal("Ana", message.To[0].Name);
        Assert.Contains("style=\"box-sizing: border-box;", message.HtmlBody);
        Assert.Contains("# Order #1042 shipped", message.TextBody);
        Assert.Equal("shipment", message.GetHeader("X-Tag"));
        Assert.Equal("1042", message.GetHeader("X-Metadata-order_id"));
        var part = Assert.Single(message.Parts);
        Assert.Equal("invoice.txt", part.FileName);
        Assert.Contains("Content-Type: multipart/mixed", sent!.Raw);
        Assert.Contains("Content-Type: multipart/alternative", sent.Raw);
    }

    [Fact]
    public async Task Build_style_mailable_gets_laravels_default_subject_and_priority()
    {
        using var services = MailTestServices.Build();
        await services.GetRequiredService<IMailer>().To("bob@example.com").SendAsync(new WelcomeAboard { Name = "Bob" });
        var message = Assert.Single(ArrayOf(services).Messages).Original;
        Assert.Equal("Welcome Aboard", message.Subject);
        Assert.Equal("<p>Welcome, Bob</p>", message.HtmlBody);
        Assert.Null(message.TextBody);
        Assert.Equal(1, message.Priority);
    }

    [Theory]
    [InlineData("OrderShipped", "Order Shipped")]
    [InlineData("PostPublishedNotification", "Post Published Notification")]
    [InlineData("ABTest", "A B Test")]
    [InlineData("Simple", "Simple")]
    public void Default_subject_is_str_title_of_str_snake(string name, string subject)
        => Assert.Equal(subject, Mailable.DefaultSubject(name));

    [Fact]
    public void Render_returns_the_html_for_browser_preview()
    {
        using var services = MailTestServices.Build();
        var html = new OrderShipped(Order).Render(services);
        Assert.StartsWith("<!DOCTYPE html PUBLIC", html);
        Assert.Contains("Ana &amp; Bob", html);
        var response = MailPreview.Response(new OrderShipped(Order), services);
        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public async Task Global_to_redirects_every_message_as_laravels_mail_to()
    {
        using var services = MailTestServices.Build(o => o.To = new Address("catch@example.com"));
        await services.GetRequiredService<IMailer>().To("real@example.com").Cc("cc@example.com").SendAsync(new WelcomeAboard());
        var message = Assert.Single(ArrayOf(services).Messages).Original;
        Assert.Equal("catch@example.com", Assert.Single(message.To).Email);
        Assert.Empty(message.Cc);
    }

    [Fact]
    public async Task A_message_sending_listener_returning_false_cancels_the_send()
    {
        using var services = MailTestServices.Build(more: s =>
            s.AddEvents(events => events.Listen<MessageSending>(e => (object?)(e.Message.Subject != "Welcome Aboard"))));
        var sent = await services.GetRequiredService<IMailer>().To("x@example.com").SendAsync(new WelcomeAboard());
        Assert.Null(sent);
        Assert.Empty(ArrayOf(services).Messages);
    }

    [Fact]
    public async Task Raw_and_html_sends_use_the_callback()
    {
        using var services = MailTestServices.Build();
        var mailer = services.GetRequiredService<IMailer>();
        await mailer.RawAsync("plain body", m => m.To("a@example.com").Subject("Raw"));
        await mailer.HtmlAsync("<b>bold</b>", m => m.To("a@example.com").Subject("Html"));
        var messages = ArrayOf(services).Messages;
        Assert.Equal("plain body", messages[0].Original.TextBody);
        Assert.Equal("<b>bold</b>", messages[1].Original.HtmlBody);
    }

    [Fact]
    public async Task Embedded_images_are_inline_parts_with_a_content_id()
    {
        using var services = MailTestServices.Build();
        await services.GetRequiredService<IMailer>().HtmlAsync("<p>logo</p>", m =>
        {
            var cid = m.EmbedData(new byte[] { 1, 2, 3 }, "logo.png", "image/png");
            Assert.StartsWith("cid:", cid);
            m.To("a@example.com");
        });
        var sent = Assert.Single(ArrayOf(services).Messages);
        var part = Assert.Single(sent.Original.Parts);
        Assert.True(part.Inline);
        Assert.Contains("multipart/related", sent.Raw);
        Assert.Contains("Content-ID: <" + part.ContentId + ">", sent.Raw);
    }

    [Fact]
    public void Mime_writer_encodes_non_ascii_subjects_and_quoted_printable_bodies()
    {
        var message = new MimeMessage { Subject = "Olá — ação ✓", TextBody = "linha com acentuação = e uma linha muito longa " + new string('x', 100) };
        message.From.Add(new Address("from@example.com", "Zé Ninguém"));
        message.To.Add(new Address("to@example.com"));
        var raw = MimeWriter.ToString(message);
        Assert.Contains("Subject: =?utf-8?Q?", raw);
        Assert.Contains("From: =?utf-8?Q?Z=C3=A9_Ningu=C3=A9m?= <from@example.com>", raw);
        Assert.Contains("Content-Transfer-Encoding: quoted-printable", raw);
        Assert.Contains("=3D", raw);
        Assert.All(raw.Split("\r\n"), line => Assert.True(line.Length <= 998));
        Assert.Contains("MIME-Version: 1.0", raw);
    }

    [Fact]
    public async Task Failover_uses_the_next_mailer_when_the_first_fails()
    {
        using var services = MailTestServices.Build(o =>
        {
            o.Add("broken", static (_, _) => new BrokenTransport());
            o.AddArray("backup");
            o.AddFailover("failover", ["broken", "backup"]);
            o.Default = "failover";
        });
        await services.GetRequiredService<IMailer>().To("a@example.com").SendAsync(new WelcomeAboard());
        Assert.Single(ArrayOf(services, "backup").Messages);
    }

    [Fact]
    public async Task Failover_throws_when_every_mailer_fails()
    {
        using var services = MailTestServices.Build(o =>
        {
            o.Add("broken", static (_, _) => new BrokenTransport());
            o.Add("broken2", static (_, _) => new BrokenTransport());
            o.AddFailover("failover", ["broken", "broken2"]);
            o.Default = "failover";
        });
        var e = await Assert.ThrowsAsync<TransportException>(() => services.GetRequiredService<IMailer>().To("a@example.com").SendAsync(new WelcomeAboard()));
        Assert.Contains("All transports failed", e.Message);
    }

    [Fact]
    public async Task Round_robin_spreads_messages_over_its_mailers()
    {
        using var services = MailTestServices.Build(o =>
        {
            o.AddArray("one");
            o.AddArray("two");
            o.AddRoundRobin("roundrobin", ["one", "two"]);
            o.Default = "roundrobin";
        });
        var mailer = services.GetRequiredService<IMailer>();
        for (var i = 0; i < 4; i++)
            await mailer.To("a@example.com").SendAsync(new WelcomeAboard());
        Assert.Equal(2, ArrayOf(services, "one").Messages.Count);
        Assert.Equal(2, ArrayOf(services, "two").Messages.Count);
    }

    [Fact]
    public async Task The_log_mailer_writes_the_raw_message_to_the_log()
    {
        var logger = new ListLogger();
        var transport = new LogTransport(logger);
        var message = new MimeMessage { Subject = "Logged", TextBody = "body" };
        message.From.Add(new Address("a@example.com"));
        message.To.Add(new Address("b@example.com"));
        await transport.SendAsync(message);
        Assert.Contains("Subject: Logged", Assert.Single(logger.Lines));
    }

    [Fact]
    public async Task A_queued_mailable_round_trips_through_the_queue_payload()
    {
        using var services = MailTestServices.Build(more: s => s.AddQueue(q => q.AddSync()));
        await using var scope = services.CreateAsyncScope();
        var mailable = new QueuedWelcome { Name = "Ana" };
        mailable.Subject("Queued hello").Locale("pt").Tag("welcome").Metadata("k", "v").AttachData([1, 2], "a.bin");
        var sent = await scope.ServiceProvider.GetRequiredService<IMailManager>().To(new Address("ana@example.com", "Ana")).SendAsync(mailable);
        Assert.Null(sent);
        var message = Assert.Single(ArrayOf(services).Messages).Original;
        Assert.Equal("Queued hello", message.Subject);
        Assert.Equal("<p>Hi Ana</p>", message.HtmlBody);
        Assert.Equal("Ana", message.To[0].Name);
        Assert.Equal("welcome", message.GetHeader("X-Tag"));
        Assert.Equal("v", message.GetHeader("X-Metadata-k"));
        Assert.Equal("a.bin", Assert.Single(message.Parts).FileName);
    }

    private sealed class BrokenTransport : ITransport
    {
        public Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default)
            => throw new TransportException("Connection refused");
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
