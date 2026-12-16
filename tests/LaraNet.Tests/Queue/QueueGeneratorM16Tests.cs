using System.Collections.Immutable;
using LaraNet.Core.Queue;
using LaraNet.Generators.Queue;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace LaraNet.Tests.Queue;

/// <summary>M16: the queue generator's output and its diagnostics LN220–LN232.</summary>
public sealed class QueueGeneratorM16Tests
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);

    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using System.Text.Json.Serialization;
        using LaraNet.Core.Queue;
        using LaraNet.Core.Events;
        namespace App;

        """;

    private static (ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Errors, string Source) Run(string source)
    {
        // Touch Core so it is loaded and referenced.
        _ = typeof(Job);
        var compilation = CSharpCompilation.Create(
            "QueueApp",
            [CSharpSyntaxTree.ParseText(Usings + source, Parse, path: "/app/Jobs.cs")],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                .Select(static a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new QueueGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var generated = string.Join("\n", output.SyntaxTrees.Skip(1).Select(static t => t.ToString()));
        return (diagnostics, errors, generated);
    }

    private static void AssertDiagnostic(string source, string id)
    {
        var (diagnostics, _, _) = Run(source);
        Assert.Contains(diagnostics, d => d.Id == id);
        Assert.All(diagnostics, d => Assert.StartsWith("LN2", d.Id));
    }

    [Fact]
    public void A_valid_job_compiles_and_registers()
    {
        var (diagnostics, errors, source) = Run("""
            public sealed class SendInvoice(int invoiceId, string email) : Job, IShouldQueue
            {
                public int InvoiceId { get; } = invoiceId;
                public string Email { get; } = email;
                public string? Note { get; set; }
                public override int? Tries => 3;
                public Task Handle(IServiceProvider services, CancellationToken ct) => Task.CompletedTask;
                public void Failed(Exception e) { }
            }
            public sealed class Done : QueueCallback
            {
                public void Handle(Batch batch) { }
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("ModuleInitializer", source);
        Assert.Contains("\"App.SendInvoice\"", source);
        Assert.Contains("\"App.Done\"", source);
        Assert.DoesNotContain("\"Tries\"", source);
    }

    [Fact]
    public void Nested_types_use_the_runtime_full_name()
    {
        var (diagnostics, errors, source) = Run("""
            public static class Outer
            {
                public sealed class Inner : Job, IShouldQueue { public void Handle() { } }
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("\"App.Outer+Inner\"", source);
    }

    [Fact]
    public void Private_job_is_LN220() => AssertDiagnostic("""
        public static class Outer
        {
            private sealed class Hidden : Job { public void Handle() { } }
        }
        """, "LN220");

    [Fact]
    public void Missing_handle_is_LN221() => AssertDiagnostic("public sealed class NoHandle : Job { }", "LN221");

    [Fact]
    public void Two_handles_is_LN222() => AssertDiagnostic("""
        public sealed class Twice : Job
        {
            public void Handle() { }
            public Task HandleAsync() => Task.CompletedTask;
        }
        """, "LN222");

    [Fact]
    public void Bad_return_type_is_LN223() => AssertDiagnostic("public sealed class Returns : Job { public int Handle() => 1; }", "LN223");

    [Fact]
    public void Unsupported_property_is_LN224() => AssertDiagnostic("""
        public sealed class Thing { public int X { get; set; } }
        public sealed class Unsupported : Job
        {
            public Thing? Value { get; set; }
            public void Handle() { }
        }
        """, "LN224");

    [Fact]
    public void A_json_context_entry_makes_a_complex_property_supported()
    {
        var (diagnostics, errors, _) = Run("""
            public sealed class Thing { public int X { get; set; } }
            [JsonSerializable(typeof(Thing))]
            public sealed partial class AppJson : JsonSerializerContext;
            public sealed class Supported : Job
            {
                public Thing? Value { get; set; }
                public void Handle() { }
            }
            """);
        Assert.Empty(diagnostics);
        // The System.Text.Json generator does not run here, so only AppJson's own members are missing.
        Assert.All(errors, e => Assert.True(e.GetMessage().Contains("AppJson") || e.Id == "CS7036", e.ToString()));
    }

    [Fact]
    public void Ambiguous_constructors_are_LN225() => AssertDiagnostic("""
        public sealed class TwoCtors : Job
        {
            public TwoCtors(int a) { }
            public TwoCtors(string b) { }
            public void Handle() { }
        }
        """, "LN225");

    [Fact]
    public void Constructor_parameter_without_property_is_LN226() => AssertDiagnostic("""
        public sealed class Lost(int secret) : Job
        {
            private readonly int _secret = secret;
            public void Handle() { }
        }
        """, "LN226");

    [Fact]
    public void Generic_job_is_LN227() => AssertDiagnostic("public sealed class Generic<T> : Job { public void Handle() { } }", "LN227");

    [Fact]
    public void Listener_without_handle_is_LN228() => AssertDiagnostic("public sealed class Deaf : IListener { public void Other() { } }", "LN228");

    [Fact]
    public void Queued_listener_on_an_abstract_event_is_LN229() => AssertDiagnostic("""
        public abstract class BaseEvent { }
        public sealed class QueuedListener : IListener, IShouldQueue { public void Handle(BaseEvent e) { } }
        """, "LN229");

    [Fact]
    public void Unsupported_model_key_is_LN230() => AssertDiagnostic("""
        public sealed class Model : IQueueableEntity<DateTime> { public DateTime QueueableId => default; }
        public sealed class UsesModel : Job
        {
            public Model? Model { get; set; }
            public void Handle() { }
        }
        """, "LN230");

    [Fact]
    public void Get_only_auto_property_without_constructor_is_LN231_warning()
    {
        var (diagnostics, errors, _) = Run("""
            public sealed class Forgetful : Job
            {
                public int Value { get; } = 5;
                public void Handle() { }
            }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LN231", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Empty(errors);
    }

    [Fact]
    public void Exception_parameter_on_Handle_is_LN232() => AssertDiagnostic("public sealed class Wrong : Job { public void Handle(Exception e) { } }", "LN232");

    [Fact]
    public void Batch_parameter_on_a_job_is_LN232() => AssertDiagnostic("public sealed class Wrong : Job { public void Handle(Batch b) { } }", "LN232");

    [Fact]
    public void Models_are_written_as_class_and_id()
    {
        var (diagnostics, errors, source) = Run("""
            public sealed class Post : IQueueableEntity<long> { public long QueueableId { get; set; } }
            [DeleteWhenMissingModels]
            public sealed class PublishPost(Post post) : Job, IShouldQueue
            {
                public Post Post { get; } = post;
                public void Handle() { }
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("WriteModel<global::App.Post, long>", source);
        Assert.Contains("ReadModelAsync<global::App.Post, long>", source);
        Assert.Contains("DeleteWhenMissingModelsDefaults[typeof(global::App.PublishPost)] = true", source);
    }

    [Fact]
    public void Listener_handlers_and_discovery_are_generated()
    {
        var (diagnostics, errors, source) = Run("""
            public sealed class Shipped { public int Id { get; set; } }
            public sealed class Notify(IServiceProvider services) : IListener, IShouldQueue
            {
                public void Handle(Shipped e, CancellationToken ct) { }
                public void Failed(Shipped e, Exception ex) { }
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Empty(errors);
        Assert.Contains("DiscoveredListeners", source);
        Assert.Contains("typeof(global::App.Notify)", source);
        Assert.Contains("\"App.Shipped\"", source);
        Assert.Contains("QueueableKind.Data", source);
    }
}
