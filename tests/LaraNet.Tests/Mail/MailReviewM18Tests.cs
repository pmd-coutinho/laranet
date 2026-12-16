extern alias Sample;

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using LaraNet.Core.Queue;
using LaraNet.Mail;
using LaraNet.Mail.Mime;
using LaraNet.Mail.Transport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>A queued mailable whose content is set with the fluent methods after it is made.</summary>
public sealed class QueuedFluent : Mailable, IShouldQueue
{
}

/// <summary>
/// M18 review fixes that need no server: header injection through every header API (M1), RFC 2231 file names
/// (M2), address checks and IDN (m2), fluent content on queued mailables (m1), secured Markdown echoes (m3), long
/// header words (N2), the PoC's MAIL_* settings (N5) and the test seam (N6).
/// </summary>
public sealed class MailReviewM18Tests
{
    private const string Injection = "x\r\nBcc: evil@example.com";

    private static MimeMessage Message()
    {
        var message = new MimeMessage { Subject = "Hi", TextBody = "Body" };
        message.From.Add(new Address("from@example.com"));
        message.To.Add(new Address("to@example.com"));
        return message;
    }

    private static string HeaderSection(MimeMessage message)
    {
        var raw = MimeWriter.ToString(message);
        return raw[..raw.IndexOf("\r\n\r\n", StringComparison.Ordinal)];
    }

    private static void NoInjectedHeader(string headers)
    {
        Assert.DoesNotContain("\r\nBcc:", headers, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\nBcc:", headers.Replace("\r\n", " ", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        foreach (var line in headers.Split("\r\n"))
            Assert.DoesNotContain(line, static c => c is '\r' or '\n');
    }

    // M1: every API that writes a header refuses CR, LF and controls, or encodes them.

    [Theory]
    [InlineData("text/plain\r\nBcc: evil@example.com")]
    [InlineData("text/plain\n")]
    [InlineData("text/plain; charset=x")]
    [InlineData("text")]
    [InlineData("text/pl ain")]
    [InlineData("text/plain\0")]
    public void M1_WithMime_refuses_anything_but_type_slash_subtype(string mime)
        => Assert.Throws<ArgumentException>(() => Attachment.FromData([1], "a.bin").WithMime(mime));

    [Fact]
    public void M1_WithMime_keeps_a_valid_type() => Assert.Equal("application/vnd.ms-excel", Attachment.FromData([1], "a.bin").WithMime("application/vnd.ms-excel").Mime);

    [Theory]
    [InlineData("id@example.com\r\nBcc: evil@example.com")]
    [InlineData("id@example.com\n")]
    [InlineData("no-at-sign")]
    [InlineData("a b@example.com")]
    [InlineData("id@exa\tmple.com")]
    public void M1_Headers_MessageId_and_References_refuse_what_is_not_an_addr_spec(string id)
    {
        Assert.Throws<ArgumentException>(() => new Headers { MessageId = id });
        Assert.Throws<ArgumentException>(() => new Headers { References = ["ok@example.com", id] });
        Assert.Throws<ArgumentException>(() => Message().MessageId = id);
    }

    [Fact]
    public void M1_Headers_MessageId_and_References_take_angle_brackets_and_write_them_once()
    {
        var headers = new Headers { MessageId = "<one@example.com>", References = ["<two@example.com>", "three@[127.0.0.1]"] };
        Assert.Equal("one@example.com", headers.MessageId);
        Assert.Equal("<two@example.com> <three@[127.0.0.1]>", headers.ReferencesString);
    }

    [Theory]
    [InlineData("text/plain\r\nBcc: evil@example.com", null)]
    [InlineData("image/png", "cid@example.com\r\nBcc: evil@example.com")]
    [InlineData("image/png", "no-at")]
    public void M1_MimePart_refuses_bad_content_types_and_ids(string type, string? contentId)
        => Assert.Throws<ArgumentException>(() => new MimePart(new byte[] { 1 }, "a.png", type, inline: contentId is not null, contentId: contentId));

    [Fact]
    public void M1_the_custom_headers_are_read_only_and_checked()
    {
        var message = Message();
        Assert.False(message.Headers is IList<KeyValuePair<string, string>> { IsReadOnly: false });
        Assert.Throws<ArgumentException>(() => message.AddHeader("X-Ok", Injection));
        Assert.Throws<ArgumentException>(() => message.SetHeader("X-Ok", Injection));
        Assert.Throws<ArgumentException>(() => message.AddHeader("Bcc: evil@example.com\r\nX", "v"));
        Assert.Throws<ArgumentException>(() => message.AddHeader("X Space", "v"));
    }

    [Fact]
    public void M1_subjects_with_line_breaks_are_encoded_and_display_names_with_them_refused()
    {
        Assert.Throws<ArgumentException>(() => new Address("ana@example.com", Injection));
        Assert.Throws<ArgumentException>(() => new Address("ana@example.com", "Line\nBreak"));
        var message = Message();
        message.Subject = Injection;
        message.To.Add(new Address("ana@example.com", "Ana \"Q\" <x> \u0001"));
        var headers = HeaderSection(message);
        NoInjectedHeader(headers);
        Assert.Contains("Subject: =?utf-8?", headers, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ana@example.com\r\nBcc: evil@example.com")]
    [InlineData("ana@exam\nple.com")]
    [InlineData("ana\t@example.com")]
    [InlineData("ana\0@example.com")]
    [InlineData("ana@example.com>")]
    [InlineData("ana..b@example.com")]
    [InlineData("@example.com")]
    [InlineData("ana@")]
    public void M1_m2_addresses_with_controls_or_bad_syntax_are_refused(string email)
        => Assert.Throws<ArgumentException>(() => new Address(email));

    [Fact]
    public async Task M1_mailable_tags_metadata_and_attachment_names_cannot_inject_headers()
    {
        using var services = MailTestServices.Build();
        var mail = services.GetRequiredService<IMailManager>();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => mail.To("ana@example.com").SendAsync(new QueuedWelcomeNow().Tag(Injection)));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => mail.To("ana@example.com").SendAsync(new QueuedWelcomeNow().Metadata("k", Injection)));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => mail.To("ana@example.com").SendAsync(new QueuedWelcomeNow().Metadata("k\r\nBcc", "v")));

        var sent = await mail.To("ana@example.com").SendAsync(new QueuedWelcomeNow().Subject(Injection).AttachData([1, 2], "a\r\nBcc: evil@example.com.bin"));
        var raw = sent!.Raw;
        NoInjectedHeader(raw[..raw.IndexOf("\r\n\r\n", StringComparison.Ordinal)]);
        Assert.DoesNotContain("\r\nBcc:", raw, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class QueuedWelcomeNow : Mailable
    {
        public override Content? Content() => new() { HtmlString = "<p>Hi</p>" };
    }

    // M2: RFC 2231 parameters, as Symfony's ParameterizedHeader writes them.

    [Fact]
    public void M2_a_non_ascii_file_name_is_written_as_rfc_2231()
    {
        Assert.Equal("filename*=utf-8''relat%C3%B3rio%20%C3%A7.pdf", MimeWriter.Parameter("filename", "relatório ç.pdf"));
        Assert.Equal("filename=report.pdf", MimeWriter.Parameter("filename", "report.pdf"));
        Assert.Equal("filename=\"my report.pdf\"", MimeWriter.Parameter("filename", "my report.pdf"));
    }

    [Fact]
    public void M2_a_long_non_ascii_name_is_split_into_numbered_continuations()
    {
        var name = string.Concat(Enumerable.Repeat("ação-", 20)) + ".pdf";
        var parameter = MimeWriter.Parameter("filename", name);
        Assert.StartsWith("filename*0*=utf-8''", parameter, StringComparison.Ordinal);
        Assert.Contains("filename*1*=", parameter, StringComparison.Ordinal);
        var lines = parameter.Split("\r\n ");
        Assert.All(lines, static line => Assert.True(line.Length <= 78, line));
        // The pieces join back to the name (RFC 2231 section 3).
        var joined = string.Concat(lines.Select(static (l, i) => l[(l.IndexOf('=') + 1)..].TrimEnd(';')));
        Assert.Equal(name, Uri.UnescapeDataString(joined["utf-8''".Length..]));
    }

    [Fact]
    public void M2_the_attachment_headers_carry_name_and_filename()
    {
        var message = Message();
        message.Parts.Add(new MimePart(new byte[] { 1 }, "relatório ç.pdf", "application/pdf"));
        var raw = MimeWriter.ToString(message);
        Assert.Contains("Content-Type: application/pdf; name*=utf-8''relat%C3%B3rio%20%C3%A7.pdf", raw, StringComparison.Ordinal);
        Assert.Contains("Content-Disposition: attachment; name*=utf-8''relat%C3%B3rio%20%C3%A7.pdf;\r\n filename*=utf-8''relat%C3%B3rio%20%C3%A7.pdf", raw, StringComparison.Ordinal);
    }

    // m2: IDN domains go out as punycode.

    [Fact]
    public void m2_an_idn_domain_is_encoded_for_the_envelope_and_headers()
    {
        var address = new Address("a@exämple.com", "A");
        Assert.Equal("a@exämple.com", address.Email);
        Assert.Equal("a@xn--exmple-cua.com", address.EncodedEmail);
        var message = Message();
        message.To.Add(address);
        Assert.Contains("<a@xn--exmple-cua.com>", HeaderSection(message), StringComparison.Ordinal);
        Assert.Equal("a@xn--exmple-cua.com", SmtpEnvelope.Create(message).Recipients[^1].EncodedEmail);
    }

    // m1: fluent content on a queued mailable.

    [Fact]
    public async Task m1_a_queued_mailable_with_fluent_html_sends_it()
    {
        using var services = MailTestServices.Build(more: s => s.AddQueue(q => q.AddSync()));
        await using var scope = services.CreateAsyncScope();
        var mailable = new QueuedFluent();
        mailable.Subject("Fluent").Html("<p>From Html()</p>");
        Assert.Null(await scope.ServiceProvider.GetRequiredService<IMailManager>().To("ana@example.com").SendAsync(mailable));
        var message = Assert.Single(((ArrayTransport)services.GetRequiredService<IMailManager>().Mailer("array").Transport).Messages).Original;
        Assert.Equal("<p>From Html()</p>", message.HtmlBody);
    }

    [Fact]
    public async Task m1_a_queued_mailable_with_fluent_content_that_cannot_travel_is_refused_at_dispatch()
    {
        using var services = MailTestServices.Build(more: s => s.AddQueue(q => q.AddSync()));
        await using var scope = services.CreateAsyncScope();
        var mail = scope.ServiceProvider.GetRequiredService<IMailManager>();
        var view = new LaraNet.Tests.Views_Mail_PlainMarkdown(new PlainMarkdownModel("Ana", 1));
        foreach (var mailable in (Mailable[])[new QueuedFluent().Markdown(view), new QueuedFluent().View(view), new QueuedFluent().Html("<p/>").Text(view), new QueuedFluent().Html("<p/>").WithMessage(static _ => { })])
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => mail.To("ana@example.com").SendAsync(mailable));
            Assert.Contains("queued", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    // m3: Markdown::withSecuredEncoding.

    private static async Task<string> OrderHtml(bool secured)
    {
        using var services = MailTestServices.Build(o => o.Markdown.SecuredEncoding = secured);
        var order = new OrderShippedModel(7, "[click](https://evil.example) \\ x", "https://shop.example.com/o/7", [], null);
        var sent = await services.GetRequiredService<IMailManager>().To("ana@example.com").SendAsync(new OrderShipped(order));
        return sent!.Original.HtmlBody!;
    }

    [Fact]
    public async Task m3_secured_encoding_keeps_user_data_from_becoming_a_link()
    {
        var html = await OrderHtml(secured: true);
        Assert.DoesNotContain("href=\"https://evil.example\"", html, StringComparison.Ordinal);
        Assert.Contains("[click](https://evil.example) \\ x", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task m3_without_secured_encoding_markdown_in_data_is_parsed_as_laravel_does_by_default()
        => Assert.Contains("href=\"https://evil.example\"", await OrderHtml(secured: false), StringComparison.Ordinal);

    [Fact]
    public void m3_the_poc_turns_secured_encoding_on()
    {
        var services = new ServiceCollection();
        Sample::Publishing.App.App.Notifications.AppNotifications.Register(services, withDatabase: false);
        using var provider = services.BuildServiceProvider();
        Assert.True(provider.GetRequiredService<MailOptions>().Markdown.SecuredEncoding);
    }

    // N2: a word too long for one header line.

    [Fact]
    public void N2_a_header_word_longer_than_998_octets_is_encoded_so_no_line_is_too_long()
    {
        var message = Message();
        message.Subject = new string('a', 1200);
        message.AddHeader("X-Long", "short " + new string('b', 1100));
        foreach (var line in HeaderSection(message).Split("\r\n"))
            Assert.True(line.Length <= 998, $"line of {line.Length}");
    }

    // V1: no header line over 998 octets, whatever the input.

    [Fact]
    public void V1_long_display_names_are_folded_and_every_line_stays_within_998_octets()
    {
        var message = Message();
        message.To.Clear();
        message.To.Add(new Address("ascii@example.com", string.Join(' ', Enumerable.Repeat("Name", 500))));
        message.To.Add(new Address("word@example.com", new string('n', 2000)));
        message.To.Add(new Address("quoted@example.com", string.Join(' ', Enumerable.Repeat("a,b", 600))));
        message.Cc.Add(new Address("accents@example.com", new string('é', 600)));
        message.ReplyTo.AddRange(Enumerable.Range(0, 200).Select(static i => new Address($"r{i}@example.com", "Reply " + i)));
        var headers = HeaderSection(message);
        foreach (var line in headers.Split("\r\n"))
            Assert.True(Encoding.UTF8.GetByteCount(line) <= 998, $"line of {line.Length}");
        Assert.Contains("\r\n =?utf-8?Q?", headers, StringComparison.Ordinal);
    }

    [Fact]
    public void V1_addresses_ids_and_types_too_long_for_a_header_line_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new Address(new string('a', 1000) + "@example.com"));
        Assert.Throws<ArgumentException>(() => new Address("a@" + string.Join('.', Enumerable.Repeat(new string('d', 60), 16)) + ".com"));
        Assert.Throws<ArgumentException>(() => Message().MessageId = new string('i', 1000) + "@example.com");
        Assert.Throws<ArgumentException>(() => new Headers { MessageId = new string('i', 1000) + "@example.com" });
        Assert.Throws<ArgumentException>(() => new MimePart(new byte[] { 1 }, "a.png", "image/png", inline: true, contentId: new string('c', 1000) + "@example.com"));
        Assert.Throws<ArgumentException>(() => Attachment.FromData([1], "a.bin").WithMime("application/" + new string('x', 2000)));
        // At the limits they are kept.
        Assert.NotNull(new Address(new string('a', 64) + "@" + string.Join('.', Enumerable.Repeat(new string('d', 63), 3)) + ".com"));
        Assert.Equal("application/" + new string('x', 127), Attachment.FromData([1], "a.bin").WithMime("application/" + new string('x', 127)).Mime);
    }

    // V9: quoted local parts follow RFC 5322's quoted-string.

    [Theory]
    [InlineData("\"a b\"@example.com", true)]
    [InlineData("\"a\\\"b\"@example.com", true)]
    [InlineData("\"a>b\"@example.com", true)]
    [InlineData("\"a\"b\"@example.com", false)]
    [InlineData("\"a\\\"@example.com", false)]
    [InlineData("\"\"@example.com", false)]
    public void V9_quoted_local_parts_need_quoted_pairs_for_quote_and_backslash(string email, bool valid)
    {
        if (valid)
            Assert.Equal(email, new Address(email).Email);
        else
            Assert.Throws<ArgumentException>(() => new Address(email));
    }

    // N5: MAIL_* for the PoC's smtp mailer.

    [Fact]
    public void N5_the_poc_reads_mail_require_tls_and_the_other_mail_variables()
    {
        var env = new Dictionary<string, string> { ["MAIL_HOST"] = "smtp.example.com", ["MAIL_PORT"] = "587", ["MAIL_USERNAME"] = "u", ["MAIL_PASSWORD"] = "p", ["MAIL_REQUIRE_TLS"] = "true", ["MAIL_SCHEME"] = "smtp" };
        var smtp = new SmtpOptions();
        Sample::Publishing.App.App.Notifications.AppNotifications.ConfigureSmtp(smtp, name => env.GetValueOrDefault(name));
        Assert.True(smtp.RequireTls);
        Assert.Equal(("smtp.example.com", 587, "u", "p", "smtp"), (smtp.Host, smtp.Port, smtp.Username, smtp.Password, smtp.Scheme));

        var upper = new SmtpOptions();
        Sample::Publishing.App.App.Notifications.AppNotifications.ConfigureSmtp(upper, static name => name == "MAIL_REQUIRE_TLS" ? "TRUE" : null);
        Assert.True(upper.RequireTls);

        var plain = new SmtpOptions();
        Sample::Publishing.App.App.Notifications.AppNotifications.ConfigureSmtp(plain, static _ => null);
        Assert.False(plain.RequireTls);
    }

    [Fact]
    public void The_dsn_sets_the_restart_threshold_as_symfony_does()
        => Assert.Equal(5, new SmtpOptions { Url = "smtp://127.0.0.1:2525?restart_threshold=5" }.Resolve().RestartThreshold);

    // N6: the mail package does not use Core's test seam. M19 phase 2b: except TestingHooks.On, which guards the
    // Mail and Notification fakes' seams (FakeSeams.cs) and is trimmed to false in an app's AOT output; any other
    // hook is still refused.

    [Fact]
    public void N6_the_mail_assembly_references_no_core_test_hook_but_the_fakes_guard()
    {
        using var stream = File.OpenRead(typeof(Mailable).Assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var types = reader.TypeReferences.Select(h => reader.GetTypeReference(h)).Select(t => reader.GetString(t.Namespace) + "." + reader.GetString(t.Name)).ToList();
        Assert.Contains(types, static t => t.StartsWith("LaraNet.Core.", StringComparison.Ordinal));
        Assert.Single(types, static t => t == "LaraNet.Core.Http.TestingHooks");
        var hooks = reader.MemberReferences.Select(h => reader.GetMemberReference(h))
            .Where(m => m.Parent.Kind == HandleKind.TypeReference
                && reader.GetString(reader.GetTypeReference((TypeReferenceHandle)m.Parent).Name) == "TestingHooks")
            .Select(m => reader.GetString(m.Name)).Distinct().ToList();
        Assert.Equal(["get_On"], hooks);
    }
}
