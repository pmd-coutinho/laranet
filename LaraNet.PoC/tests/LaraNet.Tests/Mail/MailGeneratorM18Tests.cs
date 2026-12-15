using System.Collections.Immutable;
using LaraNet.Generators.Mail;
using LaraNet.Generators.Queue;
using LaraNet.Mail;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>
/// M18: the generated code for mailables and notifications: their queue serializers (LN280–LN286, the queue
/// generator's checks under the mail numbers), the notifiable registrations and the Via check (LN287, LN288).
/// </summary>
public sealed class MailGeneratorM18Tests
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);

    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json.Nodes;
        using LaraNet.Core.Queue;
        using LaraNet.Mail;
        using LaraNet.Notifications;
        namespace App;
        """;

    private static (ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Errors, string Source) Run(string source)
    {
        _ = typeof(Mailable);
        var compilation = CSharpCompilation.Create(
            "MailApp",
            [CSharpSyntaxTree.ParseText(Usings + source, Parse, path: "/app/Mail.cs")],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new QueueGenerator().AsSourceGenerator(), new NotificationGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var generated = string.Join("\n", output.SyntaxTrees.Skip(1).Select(static t => t.ToString()));
        return (diagnostics, errors, generated);
    }

    [Fact]
    public void Queued_mailables_notifications_and_notifiables_are_registered()
    {
        var (diagnostics, errors, source) = Run("""
            public sealed class Welcome : Mailable, IShouldQueue
            {
                public string Name { get; set; } = "";
                public int Count { get; init; }
            }
            public sealed class Published(string title) : Notification, IShouldQueue, IMailNotification
            {
                public string Title { get; } = title;
                public override IReadOnlyList<string> Via(INotifiable n) => [NotificationChannels.Mail];
                public MailMessage ToMail(INotifiable n) => new MailMessage().Line(Title);
            }
            public sealed class User : INotifiable, IQueueableEntity<long>
            {
                public long QueueableId => 1;
                public string? NotifiableKey => "1";
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("\"App.Welcome\"", source);
        Assert.Contains("\"App.Published\"", source);
        Assert.Contains("NotifiableTypes.Register<global::App.User, long>()", source);
        // The base class's own members are not payload: the job writes them itself.
        Assert.DoesNotContain("\"QueueName\"", source);
    }

    [Fact]
    public void A_queued_mailable_with_a_property_that_cannot_be_queued_is_LN281()
    {
        var (diagnostics, _, _) = Run("""
            public sealed class Bad : Mailable, IShouldQueue
            {
                public System.IO.Stream? File { get; set; }
            }
            """);
        Assert.Contains(diagnostics, d => d.Id == "LN281");
        Assert.DoesNotContain(diagnostics, d => d.Id == "LN224");
    }

    [Fact]
    public void A_mailable_that_is_not_queued_has_no_queue_errors()
    {
        var (diagnostics, errors, source) = Run("""
            public sealed class SentNow(System.IO.Stream file) : Mailable
            {
                public System.IO.Stream File { get; } = file;
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.DoesNotContain("\"App.SentNow\"", source);
    }

    [Theory]
    [InlineData("internal sealed class Outer { private sealed class Hidden : Mailable, IShouldQueue { } }", "LN280")]
    [InlineData("public sealed class Two : Notification, IShouldQueue { public Two(int a) { } public Two(string b) { } public override IReadOnlyList<string> Via(INotifiable n) => []; }", "LN282")]
    [InlineData("public sealed class Lost : Mailable, IShouldQueue { public Lost(int missing) { } }", "LN283")]
    [InlineData("public sealed class Gen<T> : Mailable, IShouldQueue { }", "LN284")]
    [InlineData("public sealed class Get : Mailable, IShouldQueue { public string Name { get; } = \"x\"; }", "LN286")]
    public void Queue_problems_report_under_the_mail_numbers(string source, string id)
    {
        var (diagnostics, _, _) = Run(source);
        Assert.Contains(diagnostics, d => d.Id == id);
        Assert.All(diagnostics, d => Assert.StartsWith("LN28", d.Id));
    }

    [Fact]
    public void A_queued_notification_with_a_model_of_unsupported_key_is_LN285()
    {
        var (diagnostics, _, _) = Run("""
            public sealed class Order : IQueueableEntity<DateTime> { public DateTime QueueableId => default; }
            public sealed class Shipped : Notification, IShouldQueue
            {
                public Order? Order { get; set; }
                public override IReadOnlyList<string> Via(INotifiable n) => [];
            }
            """);
        Assert.Contains(diagnostics, d => d.Id == "LN285");
    }

    [Fact]
    public void A_channel_without_its_interface_is_LN287()
    {
        var (diagnostics, _, _) = Run("""
            public sealed class Half : Notification, IMailNotification
            {
                public override IReadOnlyList<string> Via(INotifiable n) => [NotificationChannels.Mail, "database", "broadcast", "custom"];
                public MailMessage ToMail(INotifiable n) => new();
            }
            """);
        var ln287 = diagnostics.Where(static d => d.Id == "LN287").Select(static d => d.GetMessage()).ToList();
        Assert.Equal(2, ln287.Count);
        Assert.Contains(ln287, m => m.Contains("'database'") && m.Contains("IDatabaseNotification or IArrayNotification"));
        Assert.Contains(ln287, m => m.Contains("'broadcast'"));
    }

    [Fact]
    public void ToArray_serves_database_and_broadcast_and_dynamic_via_is_not_checked()
    {
        var (diagnostics, _, _) = Run("""
            public sealed class Ok : Notification, IArrayNotification
            {
                public override IReadOnlyList<string> Via(INotifiable n) => ["database", "broadcast"];
                public JsonObject ToArray(INotifiable n) => new();
            }
            public sealed class Dynamic : Notification
            {
                public string[] Channels { get; set; } = [];
                public override IReadOnlyList<string> Via(INotifiable n) => Channels;
            }
            """);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void A_notifiable_with_an_unsupported_key_is_LN288()
    {
        var (diagnostics, _, source) = Run("""
            public sealed class Device : INotifiable, IQueueableEntity<DateTime>
            {
                public DateTime QueueableId => default;
                public string? NotifiableKey => "d";
            }
            """);
        var d = Assert.Single(diagnostics);
        Assert.Equal("LN288", d.Id);
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.DoesNotContain("Register<global::App.Device", source);
    }
}
