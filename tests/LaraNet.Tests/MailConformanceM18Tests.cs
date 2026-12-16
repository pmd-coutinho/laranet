using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LaraNet.Core.Localization;
using LaraNet.Core.Views;
using LaraNet.Mail;
using LaraNet.Mail.Rendering;
using LaraNet.Notifications;
using LaraNet.Tests.Mail;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Mail
{
    public sealed record OrderItem(string Name, int Qty, string Price);

    public sealed record OrderShippedModel(int OrderId, string Customer, string Url, IReadOnlyList<OrderItem> Items, string? Note);

    public sealed record PlainMarkdownModel(string Name, int Count);

    /// <summary>The services the M18 tests render mail with: Laravel's recorded app name and URL, and its pt lines.</summary>
    internal static class MailTestServices
    {
        public static ServiceProvider Build(Action<MailOptions>? configure = null, Action<IServiceCollection>? more = null, int year = 2026)
        {
            var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(LaraNet.Tests.MailConformanceM18Tests.Root, "cases.json")))!;
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(new FixedYear(year));
            services.AddTranslator(options => options.AddJsonPath(LangDirectory.Value));
            services.AddMail(options =>
            {
                options.AppName = (string)cases["app"]!["name"]!;
                options.AppUrl = (string)cases["app"]!["url"]!;
                options.Default = "array";
                options.AddArray("array");
                options.From = new Address("hello@example.com", "LaraNet Mail");
                configure?.Invoke(options);
            });
            more?.Invoke(services);
            return services.BuildServiceProvider();
        }

        /// <summary>The recorded JSON lines (<c>lang/pt.json</c>), written once to a temporary folder.</summary>
        private static readonly Lazy<string> LangDirectory = new(static () =>
        {
            var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(LaraNet.Tests.MailConformanceM18Tests.Root, "cases.json")))!;
            var directory = Path.Combine(Path.GetTempPath(), "laranet-m18-lang-" + Environment.ProcessId);
            Directory.CreateDirectory(directory);
            foreach (var (locale, lines) in cases["lang"]!.AsObject())
                File.WriteAllText(Path.Combine(directory, locale + ".json"), lines!.ToJsonString());
            return directory;
        });

        private sealed class FixedYear(int year) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(year, 6, 1, 12, 0, 0, TimeSpan.Zero);

            public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        }
    }
}

namespace LaraNet.Tests
{
    /// <summary>
    /// M18: LaraNet's mail rendering against Laravel's own. <c>conformance/m18-laravel/cases.json</c> was run through
    /// Laravel 12 (illuminate/mail, league/commonmark, tijsverkoyen/css-to-inline-styles) by <c>run-laravel.sh</c>;
    /// <c>recorded/laravel.json</c> holds the output. Every case must match byte for byte.
    /// </summary>
    public sealed class MailConformanceM18Tests
    {
        internal static readonly string Root = ConformanceRoot();

        private static readonly JsonNode Cases = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "cases.json")))!;
        private static readonly JsonNode Recorded = JsonNode.Parse(File.ReadAllText(Path.Combine(Root, "recorded", "laravel.json")))!;

        public static TheoryData<string> Ids(string section)
        {
            var data = new TheoryData<string>();
            foreach (var c in Cases[section]!.AsArray())
                data.Add((string)c!["id"]!);
            return data;
        }

        private static JsonNode Case(string section, string id) => Cases[section]!.AsArray().First(c => (string)c!["id"]! == id)!;

        [Fact]
        public void Every_section_was_recorded()
        {
            foreach (var section in new[] { "markdown", "inline", "strip_tags", "notifications", "mailables" })
                Assert.Equal(Cases[section]!.AsArray().Count, Recorded[section]!.AsObject().Count);
            Assert.Equal("2026", (string)Recorded["year"]!);
        }

        [Theory]
        [MemberData(nameof(Ids), "markdown")]
        public void Markdown_matches_league_commonmark(string id)
            => Assert.Equal((string)Recorded["markdown"]![id]!, MarkdownConverter.ToHtml((string)Case("markdown", id)["text"]!));

        [Theory]
        [MemberData(nameof(Ids), "inline")]
        public void Css_inlining_matches_css_to_inline_styles(string id)
        {
            var c = Case("inline", id);
            Assert.Equal((string)Recorded["inline"]![id]!, CssInliner.Convert((string)c["html"]!, (string?)c["css"]));
        }

        [Theory]
        [MemberData(nameof(Ids), "strip_tags")]
        public void Strip_tags_matches_php(string id)
            => Assert.Equal((string)Recorded["strip_tags"]![id]!, PhpStrings.StripTags((string)Case("strip_tags", id)["text"]!));

        [Theory]
        [MemberData(nameof(Ids), "notifications")]
        public void Notification_mail_matches_laravel(string id)
        {
            var c = Case("notifications", id);
            var message = new MailMessage();
            foreach (var call in c["calls"]!.AsArray())
            {
                var args = call![1]!.AsArray();
                string Arg(int i) => (string)args[i]!;
                _ = (string)call[0]! switch
                {
                    "greeting" => message.Greet(Arg(0)),
                    "line" => message.Line(Arg(0)),
                    "lines" => message.Lines(args[0]!.AsArray().Select(static l => (string?)l)),
                    "action" => message.Action(Arg(0), Arg(1)),
                    "error" => message.Error(),
                    "success" => message.Success(),
                    "subject" => message.Subject(Arg(0)),
                    "salutation" => message.Salute(Arg(0)),
                    var other => throw new InvalidOperationException(other),
                };
            }
            using var services = MailTestServices.Build();
            var renderer = new MailRenderer(services.GetRequiredService<MailOptions>(), services);
            var locale = (string)c["locale"]!;
            var view = NotificationMailViews.Create(message);
            var expected = Recorded["notifications"]![id]!;
            Assert.Equal((string)expected["html"]!, renderer.RenderMarkdownHtml(view, null, locale));
            Assert.Equal((string)expected["text"]!, renderer.RenderMarkdownText(view, locale));
            Assert.Equal((string?)expected["subject"], message.SubjectLine);
        }

        [Theory]
        [MemberData(nameof(Ids), "mailables")]
        public void Markdown_mailable_matches_laravel(string id)
        {
            var c = Case("mailables", id);
            var data = c["data"]!;
            Template view = (string)c["view"]! switch
            {
                "mail.order-shipped" => new Views_Mail_OrderShipped(new OrderShippedModel(
                    (int)data["orderId"]!,
                    (string)data["customer"]!,
                    (string)data["url"]!,
                    [.. data["items"]!.AsArray().Select(static i => new OrderItem((string)i!["name"]!, (int)i["qty"]!, (string)i["price"]!))],
                    (string?)data["note"])),
                "mail.buttons" => new Views_Mail_Buttons((string)data["url"]!),
                "mail.plain-markdown" => new Views_Mail_PlainMarkdown(new PlainMarkdownModel((string)data["name"]!, (int)data["count"]!)),
                var other => throw new InvalidOperationException(other),
            };
            using var services = MailTestServices.Build();
            var renderer = new MailRenderer(services.GetRequiredService<MailOptions>(), services);
            var locale = (string?)c["locale"] ?? "en";
            var expected = Recorded["mailables"]![id]!;
            Assert.Equal((string)expected["html"]!, renderer.RenderMarkdownHtml(view, null, locale));
            Assert.Equal((string)expected["text"]!, renderer.RenderMarkdownText(view, locale));
        }

        private static string ConformanceRoot([CallerFilePath] string path = "")
            => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", "conformance", "m18-laravel"));
    }
}
