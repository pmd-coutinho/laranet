using LaraNet.Core.Http.Client;
using LaraNet.Mail;
using LaraNet.Mail.Transport;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using FakeHttp = LaraNet.Testing.Fakes.Http;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M24 unblocks M18's <c>Attachment::fromUrl</c>: the file is downloaded with the HTTP client when the mail is sent,
/// asynchronously, with a size limit, a timeout, at most five redirects, TLS verification pinned on, none of the
/// application's global HTTP options or middleware, and no private-network addresses unless the application allows
/// them. It goes through <c>Http.Fake</c> like any request.
/// </summary>
public sealed class MailUrlAttachmentM24Tests
{
    private static ServiceProvider Services(Action<MailOptions>? configure = null, Action<HttpClientOptions>? http = null)
        => new ServiceCollection().AddHttp(http).AddMail(options =>
        {
            options.Default = "array";
            options.AddArray("array");
            options.From = new Address("app@example.com");
            configure?.Invoke(options);
        }).BuildServiceProvider();

    private static Task<LaraNet.Mail.Mime.MimePart> Download(string url, IServiceProvider services)
        => Attachment.FromUrl(url).ToPartAsync(services);

    private static Task Echo(HttpContext context)
    {
        var headers = string.Join("\n", context.Request.Headers.Select(h => h.Key + ": " + h.Value));
        return context.Response.WriteAsync(headers);
    }

    [Fact]
    public void From_url_takes_the_name_from_the_path()
    {
        var attachment = Attachment.FromUrl("https://files.test/reports/Q1%20report.pdf?sig=1");
        Assert.Equal("Q1 report.pdf", attachment.Name);
        Assert.Equal("https://files.test/reports/Q1%20report.pdf?sig=1", attachment.Url);
        Assert.Throws<ArgumentException>(() => Attachment.FromUrl("file:///etc/passwd"));
        Assert.Throws<ArgumentException>(() => Attachment.FromUrl("/relative.pdf"));
        Assert.True(attachment.IsEquivalent(Attachment.FromUrl("https://files.test/reports/Q1%20report.pdf?sig=1")));
        Assert.False(attachment.IsEquivalent(Attachment.FromUrl("https://files.test/other.pdf")));
    }

    [Fact]
    public async Task The_download_goes_through_the_fake()
    {
        using var services = Services();
        using var fake = FakeHttp.Fake(services, [new("files.test/*", FakeHttp.Response("%PDF", 200, [new("Content-Type", "application/pdf")]))]);
        var part = await Download("https://files.test/a.pdf", services);
        Assert.Equal("%PDF", System.Text.Encoding.UTF8.GetString(part.Body.Span));
        Assert.Equal("application/pdf", part.ContentType);
        Assert.Equal("a.pdf", part.FileName);
        fake.AssertSent(r => r.Url == "https://files.test/a.pdf" && r.Method == "GET");
    }

    [Fact]
    public async Task An_invalid_served_type_falls_back_to_the_name()
    {
        using var services = Services();
        using var fake = FakeHttp.Fake(services, [new("files.test/*", FakeHttp.Response("x", 200, [new("Content-Type", "text/html\r\nBcc: victim@example.com")]))]);
        Assert.Equal("text/plain", (await Download("https://files.test/notes.txt", services)).ContentType);
    }

    [Fact]
    public async Task A_failed_download_fails_the_mail()
    {
        using var services = Services();
        using var fake = FakeHttp.Fake(services, [new("files.test/*", 404)]);
        await Assert.ThrowsAsync<RequestException>(() => Download("https://files.test/missing.pdf", services));
    }

    [Fact]
    public async Task Private_addresses_are_refused_unless_allowed()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("internal file"));
        using (var services = Services())
            await Assert.ThrowsAsync<ConnectionException>(() => Download(server.Url("/f.txt"), services));
        using (var allowed = Services(options => options.AllowPrivateNetworkAttachments = true))
            Assert.Equal("internal file", System.Text.Encoding.UTF8.GetString((await Download(server.Url("/f.txt"), allowed)).Body.Span));
    }

    [Fact]
    public async Task Downloads_are_size_limited()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync(new string('x', 4096)));
        using var services = Services(options =>
        {
            options.AllowPrivateNetworkAttachments = true;
            options.MaxUrlAttachmentBytes = 1024;
        });
        await Assert.ThrowsAsync<ResponseTooLargeException>(() => Download(server.Url("/big.bin"), services));
    }

    [Fact]
    public async Task Global_options_and_middleware_never_reach_the_attachment_host()
    {
        await using var server = await M24TestServer.StartAsync(Echo);
        using var services = Services(
            options => options.AllowPrivateNetworkAttachments = true,
            http => http
                .Global(r => r.WithToken("APP-WIDE-API-TOKEN"))
                .Global(r => r.WithHeader("X-Internal", "secret"))
                .RequestMiddleware(request => request.WithHeader("X-From-Middleware", "yes")));

        var seen = System.Text.Encoding.UTF8.GetString((await Download(server.Url("/f.txt"), services)).Body.Span);
        Assert.DoesNotContain("APP-WIDE-API-TOKEN", seen, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Internal", seen, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("X-From-Middleware", seen, StringComparison.OrdinalIgnoreCase);

        // The application's own requests still get them.
        var own = await services.GetRequiredService<HttpFactory>().GetAsync(server.Url("/own"));
        Assert.Contains("APP-WIDE-API-TOKEN", own.Body(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_global_without_verifying_does_not_turn_off_tls_for_attachments()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("secure"), tls: true);
        using var services = Services(options => options.AllowPrivateNetworkAttachments = true, http => http.Global(r => r.WithoutVerifying()));
        // The application's own requests skip verification, as it asked ...
        Assert.Equal("secure", (await services.GetRequiredService<HttpFactory>().GetAsync(server.Url("/"))).Body());
        // ... but the attachment's certificate is still checked.
        await Assert.ThrowsAsync<ConnectionException>(() => Download(server.Url("/f.txt"), services));
    }

    [Fact]
    public async Task A_url_attachment_is_downloaded_when_the_mail_is_sent()
    {
        using var services = Services();
        using var fake = FakeHttp.Fake(services, [new("files.test/*", FakeHttp.Response("%PDF", 200, [new("Content-Type", "application/pdf")]))]);
        var mailer = services.GetRequiredService<IMailManager>().Mailer();

        await mailer.RawAsync("see attached", m => m.To("a@example.com").Subject("Report")
            .AttachData("first"u8.ToArray(), "first.txt")
            .Attach(Attachment.FromUrl("https://files.test/report.pdf"))
            .AttachData("last"u8.ToArray(), "last.txt"));

        var parts = Assert.Single(((ArrayTransport)mailer.Transport).Messages).Original.Parts;
        Assert.Equal(["first.txt", "report.pdf", "last.txt"], parts.Select(p => p.FileName));
        Assert.Equal("%PDF", System.Text.Encoding.UTF8.GetString(parts[1].Body.Span));
        // Building the message did not download: the sync ToPart refuses a URL attachment.
        Assert.Throws<InvalidOperationException>(() => Attachment.FromUrl("https://files.test/x.pdf").ToPart(services));
    }
}
