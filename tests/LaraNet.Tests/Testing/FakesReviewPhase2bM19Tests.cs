using LaraNet.Core.Events;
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

using Bus = LaraNet.Testing.Fakes.Bus;
using Event = LaraNet.Testing.Fakes.Event;
using Mail = LaraNet.Testing.Fakes.Mail;
using Notification = LaraNet.Testing.Fakes.Notification;
using Queue = LaraNet.Testing.Fakes.Queue;

/// <summary>Every envelope address: Laravel's hasFrom, hasBcc and hasReplyTo read the envelope too.</summary>
public sealed class FakeFullEnvelopeMail : Mailable
{
    public override Envelope? Envelope() => new()
    {
        From = new Address("from@example.com", "From"),
        Bcc = [new Address("bcc@example.com")],
        ReplyTo = [new Address("reply@example.com")],
    };

    public override Content? Content() => new() { HtmlString = "<p>envelope</p>" };
}

/// <summary>Addressed only in Build(): an assertion on a recorded mailable must prepare it first.</summary>
public sealed class FakeBuiltMail : Mailable
{
    public override void Build() => To("built-to@example.com", null).Cc("built-cc@example.com", null).Html("<p>built</p>");
}

/// <summary>A text-only mailable: Laravel's assertions use its text as the "HTML" too.</summary>
public sealed class FakeTextOnlyMail : Mailable
{
    public override Content? Content() => new() { Text = new Views_M19_Probe(new ProbeViewModel("Zelda", "text only")) };
}

/// <summary>Two channels, one refused by ShouldSend.</summary>
public sealed class FakeTwoChannelNotice : LaraNet.Notifications.Notification, IMailNotification, IDatabaseNotification
{
    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail, NotificationChannels.Database];

    public override bool ShouldSend(INotifiable notifiable, string channel) => channel != NotificationChannels.Database;

    public MailMessage ToMail(INotifiable notifiable) => new MailMessage().Line("two channels");

    public System.Text.Json.Nodes.JsonObject ToDatabase(INotifiable notifiable) => new() { ["two"] = true };
}

/// <summary>A mail notification whose ToMail throws: Laravel calls it even under Mail::fake().</summary>
public sealed class FakeBrokenMailNotice : LaraNet.Notifications.Notification, IMailNotification
{
    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

    public MailMessage ToMail(INotifiable notifiable) => throw new InvalidOperationException("ToMail ran");
}

/// <summary>A mailable notification whose mailable's Build throws: Laravel's Mailable::send prepares it under the fake.</summary>
public sealed class FakeBrokenMailableNotice : LaraNet.Notifications.Notification, IMailableNotification
{
    public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

    public Mailable ToMail(INotifiable notifiable) => new BrokenBuild();

    private sealed class BrokenBuild : Mailable
    {
        public override void Build() => throw new InvalidOperationException("Build ran");
    }
}

/// <summary>
/// M19 phase 2b review (docs/evidence/m19-review/findings-phase2b.md): the fixes for the four minors and three nits, and
/// the tests that kill the reviewer's 16 surviving mutants.
/// </summary>
public sealed class FakesReviewPhase2bM19Tests
{
    private static ServiceProvider Services() => MailTestServices.Build(
        mail => mail.AddArray("second"),
        s =>
        {
            s.AddNotifications();
            s.AddQueue(q => q.AddSync());
            s.AddSingleton<IQueueModelResolver, TestUserResolver>();
        });

    private static ArrayTransport Transport(IServiceProvider services, string name = "array")
        => (ArrayTransport)services.GetRequiredService<IMailManager>().Mailer(name).Transport;

    private static string Fails(Action assertion) => Assert.Throws<AssertionFailedException>(assertion).Message;

    private static readonly TestUser Ana = new(1, "Ana", "ana@example.com");
    private static readonly TestUser Bob = new(2, "Bob", "bob@example.com");

    private static PostPublishedNotice Notice(string title, params string[] channels)
        => new(title, "https://example.com/p/1") { Channels = channels.Length == 0 ? [NotificationChannels.Mail] : channels };

    // ------------------------------------------------------------------ finding 1: html and plain

    [Fact]
    public async Task Under_the_mail_fake_html_and_plain_are_sent_by_the_real_mailer_and_raw_and_views_are_dropped()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);

        // Laravel's MailFake has no html() or plain(): __call hands them to the real mailer.
        Assert.NotNull(await manager.HtmlAsync("<p>html</p>", m => m.To("html@example.com")));
        Assert.NotNull(await manager.PlainAsync(new Views_M19_Probe(new ProbeViewModel("Plain", null)), m => m.To("plain@example.com")));
        // raw() and send($view) are the fake's own: dropped.
        Assert.Null(await manager.RawAsync("raw", m => m.To("raw@example.com")));
        Assert.Null(await manager.SendAsync(new Views_M19_Probe(new ProbeViewModel("View", null)), null, m => m.To("view@example.com")));

        Assert.Equal(["html@example.com", "plain@example.com"], Transport(services).Messages.Select(m => m.Original.To[0].Email));
        mail.AssertNothingOutgoing();
    }

    // ------------------------------------------------------------------ finding 2: the race

    public static TheoryData<string> Kinds => new() { "Event", "Queue", "Bus", "Mail", "Notification" };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Two_testapplications_faking_at_the_same_moment_never_both_get_a_live_fake(string kind)
    {
        await using var shared = Application.Configure()
            .WithServices(s =>
            {
                s.AddEvents();
                s.AddQueue(q => q.AddSync());
                s.AddMail(o =>
                {
                    o.Default = "array";
                    o.AddArray("array");
                });
                s.AddNotifications();
            })
            .Build();
        IDisposable Fake(TestApplication app) => kind switch
        {
            "Event" => Event.Fake(app),
            "Queue" => Queue.Fake(app),
            "Bus" => Bus.Fake(app),
            "Mail" => Mail.Fake(app),
            _ => Notification.Fake(app),
        };

        var both = 0;
        using var barrier = new Barrier(2);
        for (var round = 0; round < 2000; round++)
        {
            await using var first = TestApplication.For(shared);
            await using var second = TestApplication.For(shared);
            bool Try(TestApplication app)
            {
                barrier.SignalAndWait();
                try
                {
                    Fake(app);
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
            var results = await Task.WhenAll(Task.Run(() => Try(first)), Task.Run(() => Try(second)));
            if (results[0] && results[1])
                both++;
            Assert.True(results[0] || results[1]);
        }
        Assert.Equal(0, both);
    }

    // ------------------------------------------------------------------ finding 3: the surviving mutants

    [Fact]
    public async Task The_address_forms_check_to_only_and_every_address()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);
        await manager.To("ana@example.com").Cc(new Address("cc-only@example.com")).SendAsync(new WelcomeAboard { Name = "s" });
        await manager.To("bob@example.com").QueueAsync(new WelcomeAboard { Name = "q" });

        // Z5: an address only in Cc is not "sent to".
        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was not sent to address [cc-only@example.com]. Did you mean to use assertQueued() instead?",
            Fails(() => mail.AssertSent<WelcomeAboard>("cc-only@example.com")));
        // Z7, Z8, Z8b: the second address of a list is checked too.
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent to address [ana@example.com].",
            Fails(() => mail.AssertNotSent<WelcomeAboard>(["x@example.com", "ana@example.com"])));
        Assert.Equal("The expected [LaraNet.Tests.Mail.WelcomeAboard] mailable was not queued to address [x@example.com].",
            Fails(() => mail.AssertQueued<WelcomeAboard>(["bob@example.com", "x@example.com"])));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was queued to address [bob@example.com].",
            Fails(() => mail.AssertNotQueued<WelcomeAboard>(["x@example.com", "bob@example.com"])));
    }

    [Fact]
    public async Task A_recorded_mailable_reads_its_envelopes_from_bcc_and_reply_to_and_is_prepared_by_the_assertions()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);
        await manager.SendAsync(new FakeFullEnvelopeMail());
        await manager.SendAsync(new FakeBuiltMail());
        await manager.SendAsync(new FakeBuiltMail());

        // Z15, Z16, Z17: the envelope's From, Bcc and Reply-To, on a mailable that was never prepared.
        mail.AssertSent<FakeFullEnvelopeMail>(m => m.HasFrom("from@example.com", "From") && m.HasBcc("bcc@example.com") && m.HasReplyTo("reply@example.com"));
        mail.AssertNotSent<FakeFullEnvelopeMail>(m => m.HasFrom("other@example.com") || m.HasBcc("other@example.com") || m.HasReplyTo("other@example.com"));
        // Z41, Z41b: To and Cc set in Build() are seen once the assertion prepares the recorded mailable.
        // Two instances, so each assertion meets a mailable no other assertion has prepared.
        var built = mail.Sent<FakeBuiltMail>();
        Assert.False(built[0].HasTo("built-to@example.com"));
        Assert.False(built[1].HasCc("built-cc@example.com"));
        built[0].AssertTo("built-to@example.com");
        built[1].AssertHasCc("built-cc@example.com");
    }

    [Fact]
    public async Task The_recorded_mailer_is_the_mailables_own_when_it_names_one()
    {
        await using var services = Services();
        using var mail = Mail.Fake(services);
        // Z48: sent through the default mailer, naming "second".
        await services.GetRequiredService<IMailer>().SendAsync(new WelcomeAboard().Mailer("second"));
        Assert.Equal("second", Assert.Single(mail.Sent<WelcomeAboard>()).MailerName);
    }

    [Fact]
    public async Task The_notification_fake_keeps_the_dispatchers_locale_over_its_own_and_filters_channels_with_should_send()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        fake.Locale("de");
        await dispatcher.Locale("fr").SendAsync(Ana, Notice("fr"));
        await dispatcher.SendAsync(Ana, new FakeTwoChannelNotice());

        // Z19: the dispatcher's Locale(...) comes before the fake's.
        fake.AssertSentTo<PostPublishedNotice>(Ana, (n, _, _, locale) => locale == "fr");
        // Z22: the channels are recorded after ShouldSend filtered them.
        fake.AssertSentTo<FakeTwoChannelNotice>(Ana, (n, channels) => channels.SequenceEqual(["mail"]));
    }

    [Fact]
    public async Task Nothing_sent_to_compares_class_and_key_and_sent_applies_its_callback()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        await dispatcher.SendAsync(Ana, Notice("one"));
        await dispatcher.SendAsync(Ana, Notice("two"));

        // Z23: another instance with the same class and key is the same notifiable.
        Assert.Equal("Notifications were sent unexpectedly.", Fails(() => fake.AssertNothingSentTo(new TestUser(1, "Another Ana", "x@example.com"))));
        // Z24: Sent<T>'s callback filters.
        Assert.Equal(["two"], fake.Sent<PostPublishedNotice>(Ana, n => n.Title == "two").Select(n => n.Title));
        Assert.Equal(["one"], fake.Sent<PostPublishedNotice>(Ana, (n, _, _, _) => n.Title == "one").Select(n => n.Title));
    }

    [Fact]
    public async Task The_in_order_assertion_advances_past_each_match_and_attached_data_compares_the_type()
    {
        await using var services = Services();
        var invoice = new FakeInvoiceMail();
        // Z34: "Total" appears once, so it cannot be seen twice in order.
        Assert.EndsWith("' contains \"Total\" in specified order.", Fails(() => invoice.AssertSeeInOrderInHtml(services, ["Total", "Total"])));
        invoice.AssertSeeInOrderInHtml(services, ["Invoice", "Total"]);
        // Z39: escape matters for a value that holds an entity: with escape: false, "Ana &amp; Bob" is decoded and found;
        // escaped first, it becomes "&amp;amp;", which decodes to the literal "&amp;" the body does not hold.
        var shipped = new OrderShipped(new OrderShippedModel(1042, "Ana & Bob", "https://shop.example.com/orders/1042",
            [new OrderItem("Book <one>", 1, "$10.00"), new OrderItem("Pen", 3, "$3.00")], "Thanks!"));
        shipped.AssertSeeInOrderInHtml(services, ["Ana &amp; Bob", "Pen"], escape: false);
        Assert.EndsWith("' contains \"Ana &amp;amp; Bob\" in specified order.", Fails(() => shipped.AssertSeeInOrderInHtml(services, ["Ana &amp; Bob"])));
        // Z35: the MIME type is compared.
        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachedData("note", "note.txt", "text/html")));
        Assert.Equal("Did not find the expected attachment.", Fails(() => invoice.AssertHasAttachedData("note", "note.txt")));
    }

    // ------------------------------------------------------------------ finding 4: the call forms

    [Fact]
    public async Task Assert_not_outgoing_takes_addresses()
    {
        await using var services = Services();
        var manager = services.GetRequiredService<IMailManager>();
        using var mail = Mail.Fake(services);
        await manager.To("ana@example.com").SendAsync(new WelcomeAboard());
        await manager.To("bob@example.com").QueueAsync(new WelcomeAboard());

        mail.AssertNotOutgoing<WelcomeAboard>("cy@example.com");
        mail.AssertNotOutgoing<WelcomeAboard>(["cy@example.com", "dee@example.com"]);
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent to address [ana@example.com].", Fails(() => mail.AssertNotOutgoing<WelcomeAboard>("ana@example.com")));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was sent to address [ana@example.com].",
            Fails(() => mail.AssertNotOutgoing<WelcomeAboard>(["cy@example.com", "ana@example.com"])));
        Assert.Equal("The unexpected [LaraNet.Tests.Mail.WelcomeAboard] mailable was queued to address [bob@example.com].",
            Fails(() => mail.AssertNotOutgoing<WelcomeAboard>(["cy@example.com", "bob@example.com"])));
    }

    [Fact]
    public async Task The_notification_assertions_take_every_callback_form_for_one_notifiable_a_list_and_on_demand()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        await dispatcher.SendAsync([Ana, Bob], Notice("one", NotificationChannels.Mail, NotificationChannels.Database));
        await dispatcher.SendAsync(Ana, Notice("solo"));
        await dispatcher.Route(NotificationChannels.Mail, "guest@example.com").NotifyAsync(Notice("guest"));
        const string Name = "LaraNet.Tests.Mail.PostPublishedNotice";

        fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], (n, channels) => channels.Contains("database"));
        fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], (n, channels, notifiable) => notifiable is TestUser);
        fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], (n, channels, notifiable, locale) => locale is null);
        // Each list form checks every notifiable: "solo" went to Ana only.
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], (n, channels) => n.Title == "solo")));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], (n, channels, notifiable) => ReferenceEquals(notifiable, Ana))));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentTo<PostPublishedNotice>([Ana, Bob], (n, channels, notifiable, locale) => n.Title == "solo")));

        fake.AssertNotSentTo<PostPublishedNotice>(Ana, (n, channels, notifiable) => channels.Contains("broadcast"));
        fake.AssertNotSentTo<PostPublishedNotice>(Ana, (n, channels, notifiable, locale) => locale == "es");
        fake.AssertNotSentTo<PostPublishedNotice>([Ana, Bob], (n, channels) => channels.Contains("broadcast"));
        fake.AssertNotSentTo<PostPublishedNotice>([Ana, Bob], (n, channels, notifiable) => notifiable is FakeTeam);
        fake.AssertNotSentTo<PostPublishedNotice>([Ana, Bob], (n, channels, notifiable, locale) => locale == "es");
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>(Ana, (n, channels, notifiable) => channels.Contains("mail"))));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>(Ana, (n, channels, notifiable, locale) => locale is null)));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>([Bob, Ana], (n, channels) => n.Title == "solo")));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>([Bob, Ana], (n, channels, notifiable) => ReferenceEquals(notifiable, Ana))));
        Assert.Equal($"The unexpected [{Name}] notification was sent.", Fails(() => fake.AssertNotSentTo<PostPublishedNotice>([Bob, Ana], (n, channels, notifiable, locale) => n.Title == "solo")));

        fake.AssertSentOnDemand<PostPublishedNotice>((n, channels) => channels.SequenceEqual(["mail"]));
        fake.AssertSentOnDemand<PostPublishedNotice>((n, channels, notifiable, locale) => locale is null && n.Title == "guest");
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentOnDemand<PostPublishedNotice>((n, channels) => channels.Contains("database"))));
        Assert.Equal($"The expected [{Name}] notification was not sent.", Fails(() => fake.AssertSentOnDemand<PostPublishedNotice>((n, channels, notifiable, locale) => locale == "es")));

        Assert.Single(fake.Sent<PostPublishedNotice>(Ana, (n, channels) => channels.Contains("database")));
        Assert.Empty(fake.Sent<PostPublishedNotice>(Ana, (n, channels) => channels.Contains("broadcast")));
        Assert.Single(fake.Sent<PostPublishedNotice>(Bob, (n, channels, notifiable) => ReferenceEquals(notifiable, Bob)));
        Assert.Empty(fake.Sent<PostPublishedNotice>(Bob, (n, channels, notifiable) => ReferenceEquals(notifiable, Ana)));
    }

    // ------------------------------------------------------------------ nits

    [Fact]
    public async Task A_text_only_mailables_html_assertions_search_its_text_as_in_laravel()
    {
        await using var services = Services();
        var text = new FakeTextOnlyMail();
        text.AssertSeeInText(services, "Zelda").AssertSeeInHtml(services, "Zelda").AssertSeeInOrderInHtml(services, ["Zelda", "text only"]);
        Assert.Equal("Did not see expected text [Link] within email body.", Fails(() => text.AssertSeeInHtml(services, "Link")));
    }

    [Fact]
    public async Task Under_the_mail_fake_a_notifications_to_mail_still_runs_and_a_mailable_is_prepared()
    {
        await using var services = Services();
        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var mail = Mail.Fake(services);

        Assert.Equal("ToMail ran", (await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(Ana, new FakeBrokenMailNotice()))).Message);
        Assert.Equal("Build ran", (await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(Ana, new FakeBrokenMailableNotice()))).Message);
        mail.AssertNothingOutgoing();
        Assert.Empty(Transport(services).Messages);
    }

    [Fact]
    public async Task The_php_empty_rules_skip_zero_in_order_and_replace_an_empty_id()
    {
        await using var services = Services();
        // PHP's empty("0") is true, so SeeInOrder skips "0" (the invoice has no 0).
        new FakeInvoiceMail().AssertSeeInOrderInHtml(services, ["Invoice", "0", "Total"]);

        var dispatcher = services.GetRequiredService<INotificationDispatcher>();
        using var fake = Notification.Fake(services);
        var notice = Notice("empty id");
        notice.Id = "";
        await dispatcher.SendAsync(Ana, notice);
        Assert.False(string.IsNullOrEmpty(Assert.Single(fake.SentNotifications()).Notification.Id));
    }
}
