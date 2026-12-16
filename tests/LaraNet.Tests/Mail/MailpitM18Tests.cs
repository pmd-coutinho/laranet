using System.Net.Http.Json;
using System.Text.Json;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using LaraNet.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>
/// The Mailpit container the M18 tests send to (<c>laranet-mailpit</c>, SMTP on 127.0.0.1:19390, HTTP API on
/// 127.0.0.1:19391; see docs/decisions/2026-12-15-m18-mail.md for its <c>docker run</c>, or the repository's
/// docker-compose.yml). <c>LARANET_TEST_MAILPIT_SMTP_PORT</c> and <c>LARANET_TEST_MAILPIT_API_PORT</c> point the tests at
/// another Mailpit on 127.0.0.1. Messages are found by a unique subject.
/// </summary>
public sealed class Mailpit : IDisposable
{
    public const string Host = "127.0.0.1";
    public static readonly int SmtpPort = PortFromEnvironment("LARANET_TEST_MAILPIT_SMTP_PORT", 19390);
    public static readonly int ApiPort = PortFromEnvironment("LARANET_TEST_MAILPIT_API_PORT", 19391);

    private static int PortFromEnvironment(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var port) ? port : fallback;

    private readonly HttpClient _http = new() { BaseAddress = new Uri($"http://{Host}:{ApiPort}/"), Timeout = TimeSpan.FromSeconds(10) };

    public void Dispose() => _http.Dispose();

    /// <summary>The summaries of the messages whose subject contains <paramref name="marker"/>.</summary>
    public async Task<IReadOnlyList<JsonElement>> SearchAsync(string marker, string field = "subject")
    {
        var result = await _http.GetFromJsonAsync<JsonElement>("api/v1/search?limit=50&query=" + Uri.EscapeDataString(field + ":\"" + marker + "\""));
        return [.. result.GetProperty("messages").EnumerateArray()];
    }

    /// <summary>Waits until <paramref name="count"/> messages carry <paramref name="marker"/>, and returns them.</summary>
    public async Task<IReadOnlyList<JsonElement>> WaitForAsync(string marker, int count = 1, int seconds = 20, string field = "subject")
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var found = await SearchAsync(marker, field);
            if (found.Count >= count)
                return found;
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Mailpit has {found.Count} of {count} messages with '{marker}'.");
            await Task.Delay(100);
        }
    }

    public Task<JsonElement> MessageAsync(string id) => _http.GetFromJsonAsync<JsonElement>("api/v1/message/" + id);

    public Task<string> RawAsync(string id) => _http.GetStringAsync("api/v1/message/" + id + "/raw");

    public static string Marker() => "m18-" + Guid.NewGuid().ToString("N")[..12];
}

public sealed class MailpitM18Tests : IDisposable
{
    private readonly Mailpit _mailpit = new();

    public void Dispose() => _mailpit.Dispose();

    private static ServiceProvider Services(Action<SmtpOptions>? smtp = null) => MailTestServices.Build(o =>
    {
        o.AddSmtp("smtp", s =>
        {
            s.Host = Mailpit.Host;
            s.Port = Mailpit.SmtpPort;
            s.AutoTls = false;
            smtp?.Invoke(s);
        });
        o.Default = "smtp";
    }, s => s.AddNotifications());

    private static OrderShippedModel Order => new(7, "Zé", "https://shop.example.com/orders/7", [new OrderItem("Lamp", 2, "$40.00")], null);

    [Fact]
    public async Task A_markdown_mailable_arrives_in_mailpit_with_both_parts_and_its_attachment()
    {
        var marker = Mailpit.Marker();
        await using var services = Services();
        var mailable = new OrderShipped(Order);
        // The envelope's subject wins over Subject(), as in Laravel; the message is found by its recipient.
        mailable.Subject("ignored").Cc("cc@example.com").Bcc("bcc@example.com").ReplyTo("support@example.com", "Support");
        var sent = await services.GetRequiredService<IMailer>().To(new Address(marker + "@example.com", "Zé")).SendAsync(mailable);

        var summary = Assert.Single(await _mailpit.WaitForAsync(marker + "@example.com", field: "to"));
        var message = await _mailpit.MessageAsync(summary.GetProperty("ID").GetString()!);
        Assert.Equal("Order #7 shipped", message.GetProperty("Subject").GetString());
        Assert.Equal("hello@example.com", message.GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal("LaraNet Mail", message.GetProperty("From").GetProperty("Name").GetString());
        var to = Assert.Single(message.GetProperty("To").EnumerateArray());
        Assert.Equal("Zé", to.GetProperty("Name").GetString());
        Assert.Equal("cc@example.com", Assert.Single(message.GetProperty("Cc").EnumerateArray()).GetProperty("Address").GetString());
        Assert.Equal("bcc@example.com", Assert.Single(message.GetProperty("Bcc").EnumerateArray()).GetProperty("Address").GetString());
        Assert.Equal("Support", Assert.Single(message.GetProperty("ReplyTo").EnumerateArray()).GetProperty("Name").GetString());
        // The parts Mailpit decoded are the ones rendered, byte for byte (line ends aside).
        Assert.Equal(Normalize(sent!.Original.HtmlBody!), Normalize(message.GetProperty("HTML").GetString()!));
        Assert.Equal(Normalize(sent.Original.TextBody!), Normalize(message.GetProperty("Text").GetString()!));
        var attachment = Assert.Single(message.GetProperty("Attachments").EnumerateArray());
        Assert.Equal("invoice.txt", attachment.GetProperty("FileName").GetString());
        var raw = await _mailpit.RawAsync(summary.GetProperty("ID").GetString()!);
        Assert.Contains("X-Tag: shipment", raw);
        // Bcc travels only in the SMTP envelope (Mailpit records it as a Bcc line of its own, first in its copy).
        Assert.DoesNotContain("Bcc:", sent.Raw);
        Assert.StartsWith("Bcc: bcc@example.com", raw);
    }

    [Fact]
    public async Task The_smtp_mailer_keeps_its_connection_for_several_messages_and_authenticates()
    {
        var marker = Mailpit.Marker();
        await using var services = Services(s =>
        {
            s.Username = "user";
            s.Password = "secret";
        });
        var mailer = services.GetRequiredService<IMailer>();
        for (var i = 0; i < 3; i++)
            await mailer.RawAsync("body " + i, m => m.To("many@example.com").Subject($"Many {i} {marker}"));
        Assert.Equal(3, (await _mailpit.WaitForAsync(marker, 3)).Count);
    }

    [Fact]
    public async Task M2_non_ascii_and_long_attachment_names_arrive_whole_in_mailpit()
    {
        var marker = Mailpit.Marker();
        await using var services = Services();
        var longName = string.Concat(Enumerable.Repeat("relatório-anual-", 6)) + "ç.pdf";
        var mailable = new QueuedWelcomeNowForMailpit();
        mailable.Subject("Names " + marker).AttachData([1, 2, 3], "relatório ç.pdf").AttachData([4], longName).AttachData([5], "plain name.txt");
        await services.GetRequiredService<IMailer>().To("names@example.com").SendAsync(mailable);

        var summary = Assert.Single(await _mailpit.WaitForAsync(marker));
        var message = await _mailpit.MessageAsync(summary.GetProperty("ID").GetString()!);
        var names = message.GetProperty("Attachments").EnumerateArray().Select(static a => a.GetProperty("FileName").GetString()!).ToArray();
        Assert.Equal(["relatório ç.pdf", longName, "plain name.txt"], names);
    }

    [Fact]
    public async Task V1_long_folded_display_names_arrive_whole_in_mailpit()
    {
        var marker = Mailpit.Marker();
        await using var services = Services();
        var ascii = string.Join(' ', Enumerable.Repeat("Name, with \"quotes\"", 60));
        var accents = new string('é', 600);
        var mailable = new QueuedWelcomeNowForMailpit();
        mailable.Subject("Long names " + marker).Cc(new Address("accents@example.com", accents));
        await services.GetRequiredService<IMailer>().To(new Address("ascii@example.com", ascii)).SendAsync(mailable);

        var summary = Assert.Single(await _mailpit.WaitForAsync(marker));
        var message = await _mailpit.MessageAsync(summary.GetProperty("ID").GetString()!);
        Assert.Equal(ascii, Assert.Single(message.GetProperty("To").EnumerateArray()).GetProperty("Name").GetString());
        Assert.Equal(accents, Assert.Single(message.GetProperty("Cc").EnumerateArray()).GetProperty("Name").GetString());
    }

    private sealed class QueuedWelcomeNowForMailpit : Mailable
    {
        public override Content? Content() => new() { HtmlString = "<p>Files</p>" };
    }

    [Fact]
    public async Task Dots_at_line_starts_survive_the_data_phase()
    {
        var marker = Mailpit.Marker();
        await using var services = Services();
        var body = "first\n.\n..two dots\n.leading dot\nlast";
        await services.GetRequiredService<IMailer>().RawAsync(body, m => m.To("dots@example.com").Subject("Dots " + marker));
        var summary = Assert.Single(await _mailpit.WaitForAsync(marker));
        var message = await _mailpit.MessageAsync(summary.GetProperty("ID").GetString()!);
        Assert.Equal(body, Normalize(message.GetProperty("Text").GetString()!).TrimEnd('\n'));
    }

    [Fact]
    public async Task A_refused_connection_is_a_transport_exception()
    {
        // A socket bound to a free port but not listening: the port is ours for the test, and connecting is refused.
        using var closed = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        closed.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)closed.LocalEndPoint!).Port;
        await using var services = MailTestServices.Build(o =>
        {
            o.AddSmtp("smtp", s =>
            {
                s.Host = "127.0.0.1";
                s.Port = port;
                s.Timeout = 2;
            });
            o.Default = "smtp";
        });
        await Assert.ThrowsAsync<TransportException>(() => services.GetRequiredService<IMailer>().RawAsync("x", m => m.To("a@example.com").Subject("never")));
    }

    [Fact]
    public async Task A_mail_notification_arrives_in_mailpit_rendered_with_the_default_view()
    {
        var marker = Mailpit.Marker();
        await using var services = Services();
        var user = new TestUser(41, "Ana", "ana@example.com");
        await services.GetRequiredService<INotificationDispatcher>().SendAsync(user, new PostPublishedNotice("Hello " + marker, "https://example.com/posts/1"));

        var summary = Assert.Single(await _mailpit.WaitForAsync(marker));
        var message = await _mailpit.MessageAsync(summary.GetProperty("ID").GetString()!);
        Assert.Equal("Post published: Hello " + marker, message.GetProperty("Subject").GetString());
        Assert.Equal("ana@example.com", Assert.Single(message.GetProperty("To").EnumerateArray()).GetProperty("Address").GetString());
        var text = Normalize(message.GetProperty("Text").GetString()!);
        Assert.Contains("# Hello Ana!", text);
        Assert.Contains("Read it: https://example.com/posts/1", text);
        Assert.Contains("class=\"button button-primary\"", message.GetProperty("HTML").GetString());
    }

    [Fact]
    public async Task An_on_demand_notification_goes_to_its_route()
    {
        var marker = Mailpit.Marker();
        await using var services = Services();
        await services.GetRequiredService<INotificationDispatcher>()
            .Route("mail", new Address("guest@example.com", "Guest"))
            .NotifyAsync(new PostPublishedNotice("Guest " + marker, "https://example.com/posts/2"));
        var summary = Assert.Single(await _mailpit.WaitForAsync(marker));
        var to = Assert.Single(summary.GetProperty("To").EnumerateArray());
        Assert.Equal("guest@example.com", to.GetProperty("Address").GetString());
        Assert.Equal("Guest", to.GetProperty("Name").GetString());
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal);
}
