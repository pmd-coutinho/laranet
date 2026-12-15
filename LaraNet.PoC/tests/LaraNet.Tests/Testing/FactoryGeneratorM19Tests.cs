using System.Collections.Immutable;
using LaraNet.Data.Factories;
using LaraNet.Generators.Factories;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Testing;

/// <summary>
/// M19: the model factory generator: what it writes for a factory of an EF Core entity, and each of its diagnostics
/// (LN260 to LN268).
/// </summary>
public sealed class FactoryGeneratorM19Tests
{
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.Latest);

    private static readonly MetadataReference[] References = LoadReferences();

    private static MetadataReference[] LoadReferences()
    {
        // Load the assemblies the sources use before listing the domain's assemblies.
        _ = typeof(FactoryContext).Assembly;
        _ = typeof(DbContext).Assembly;
        return AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
            .ToArray();
    }

    private const string Model = """
        using System.Collections.Generic;
        using Microsoft.EntityFrameworkCore;
        namespace Blog;
        public sealed class Author { public int Id { get; set; } public string Name { get; set; } = ""; public List<Comment> Comments { get; set; } = []; }
        public sealed class Post { public int Id { get; set; } public string Title { get; set; } = ""; public int AuthorId { get; set; } public Author Author { get; set; } = null!; }
        public sealed class Comment { public int Id { get; set; } public string Text { get; set; } = ""; public int AuthorId { get; set; } public Author? Author { get; set; } }
        public sealed class BlogContext(DbContextOptions<BlogContext> options) : DbContext(options)
        {
            public DbSet<Author> Authors => Set<Author>();
            public DbSet<Post> Posts => Set<Post>();
            public DbSet<Comment> Comments => Set<Comment>();
        }
        """;

    private sealed record Result(ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors, string Generated);

    private static Result Run(params string[] sources)
    {
        var compilation = CSharpCompilation.Create(
            "FactoryGeneratorTest",
            sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, Parse, path: $"/app/Source{i}.cs")),
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new FactoryGenerator().AsSourceGenerator()], parseOptions: Parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        var generated = string.Join("\n", output.SyntaxTrees.Skip(sources.Length).Select(static t => t.ToString()));
        return new Result(diagnostics, errors, generated);
    }

    private static Diagnostic Single(Result result, string id)
    {
        var matches = result.Diagnostics.Where(d => d.Id == id).ToList();
        Assert.True(matches.Count == 1, $"Expected one {id}, got: {string.Join("; ", result.Diagnostics.Select(static d => $"{d.Id} {d.GetMessage()}"))}");
        return matches[0];
    }

    private static string Factories(string body) => $$"""
        using LaraNet.Data.Factories;
        namespace Blog;
        {{body}}
        """;

    private const string AuthorFactory = """
        public sealed partial class AuthorFactory : Factory<Author, AuthorFactory>
        {
            protected override void Definition(Author a, FactoryContext f) => a.Name = f.Fake.Name();
        }
        """;

    private const string PostFactory = """
        public sealed partial class PostFactory : Factory<Post, PostFactory>
        {
            protected override void Definition(Post p, FactoryContext f) => p.Title = f.Fake.Sentence();
        }
        """;

    [Fact]
    public void ValidFactories_GetNewRelationsAndTheirContext_AndCompile()
    {
        var result = Run(Model, Factories(AuthorFactory + PostFactory));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.CompileErrors);
        var code = result.Generated;
        Assert.Contains("public static global::Blog.AuthorFactory New() => new global::Blog.AuthorFactory().ConfigureNew();", code);
        Assert.Contains("protected override global::Blog.Author NewModel() => new global::Blog.Author();", code);
        Assert.Contains("GetRequiredService<global::Blog.BlogContext>", code);
        // Post belongs to Author: ForAuthor(), with the parent's factory, an IFactory or an existing author; the
        // foreign key is set from the parent's key.
        Assert.Contains("public global::Blog.PostFactory ForAuthor() => ForAuthor(global::Blog.AuthorFactory.New());", code);
        Assert.Contains("public global::Blog.PostFactory ForAuthor(global::Blog.Author parent)", code);
        Assert.Contains("AuthorId = ", code);
        // Author has posts (from Post.Author, named after the DbSet) and comments (its collection).
        Assert.Contains("public global::Blog.AuthorFactory HasPosts(int count = 1) => HasPosts(global::Blog.PostFactory.New().Count(count));", code);
        Assert.Contains("public global::Blog.AuthorFactory HasPosts(int count, global::System.Action<global::Blog.Post> state)", code);
        Assert.Contains("public global::Blog.AuthorFactory HasComments(global::LaraNet.Data.Factories.IFactory<global::Blog.Comment> factory)", code);
        // No factory for Comment: only the IFactory overload.
        Assert.DoesNotContain("HasComments(int count", code);
        Assert.Contains("[\"Title\"] = model.Title", code);
        Assert.DoesNotContain("[\"Author\"]", code); // navigations are not attributes
    }

    [Fact]
    public void LN260_TheFactoryMustBePartial()
    {
        var result = Run(Model, Factories("""
            public sealed class AuthorFactory : Factory<Author, AuthorFactory>
            {
                protected override void Definition(Author a, FactoryContext f) { }
                protected override Author NewModel() => new();
                public override System.Collections.Generic.IReadOnlyDictionary<string, object?> ToAttributes(Author a) => new System.Collections.Generic.Dictionary<string, object?>();
            }
            """));
        Assert.Equal(DiagnosticSeverity.Error, Single(result, "LN260").Severity);
        Assert.Contains("AuthorFactory", Single(result, "LN260").GetMessage());
        Assert.Empty(result.Generated);
    }

    [Fact]
    public void LN261_TheSecondTypeArgumentMustBeTheFactory()
    {
        var result = Run(Model, Factories(AuthorFactory + """
            public sealed partial class OtherFactory : Factory<Post, AuthorFactory>
            {
                protected override void Definition(Post p, FactoryContext f) { }
            }
            """));
        var diagnostic = Single(result, "LN261");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("'OtherFactory' derives from Factory<Post, AuthorFactory>", diagnostic.GetMessage());
    }

    [Fact]
    public void LN262_AModelWithoutAParameterlessConstructor_NeedsNewModel()
    {
        const string model = """
            using Microsoft.EntityFrameworkCore;
            namespace Blog;
            public sealed record Tag(string Name) { public int Id { get; set; } }
            public sealed class TagContext(DbContextOptions<TagContext> options) : DbContext(options) { public DbSet<Tag> Tags => Set<Tag>(); }
            """;
        var missing = Run(model, Factories("""
            public sealed partial class TagFactory : Factory<Tag, TagFactory>
            {
                protected override void Definition(Tag t, FactoryContext f) { }
            }
            """));
        var diagnostic = Single(missing, "LN262");
        Assert.Contains("cannot create 'Tag'", diagnostic.GetMessage());
        Assert.Contains("Override NewModel()", diagnostic.GetMessage());

        var provided = Run(model, Factories("""
            public sealed partial class TagFactory : Factory<Tag, TagFactory>
            {
                protected override Tag NewModel() => new("draft");
                protected override void Definition(Tag t, FactoryContext f) { }
            }
            """));
        Assert.Empty(provided.Diagnostics);
        Assert.Empty(provided.CompileErrors);
    }

    [Fact]
    public void LN263_TwoFactoriesForOneModel()
    {
        var result = Run(Model, Factories(AuthorFactory + """
            public sealed partial class WriterFactory : Factory<Author, WriterFactory>
            {
                protected override void Definition(Author a, FactoryContext f) { }
            }
            """));
        Assert.Contains("'Author' has two factories", Single(result, "LN263").GetMessage());
    }

    [Fact]
    public void LN264_AModelThatIsNotAnEntity_GetsNoRelationsOrContext()
    {
        var result = Run(Model, Factories("""
            public sealed class Draft { public string Title { get; set; } = ""; }
            public sealed partial class DraftFactory : Factory<Draft, DraftFactory>
            {
                protected override void Definition(Draft d, FactoryContext f) { }
            }
            """));
        var diagnostic = Single(result, "LN264");
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Empty(result.CompileErrors);
        Assert.Contains("DraftFactory New()", result.Generated);
        Assert.DoesNotContain("ResolveContext", result.Generated);
    }

    [Fact]
    public void LN265_SeveralNavigationsBack_LeaveHasToTheUser()
    {
        const string model = """
            using Microsoft.EntityFrameworkCore;
            namespace Blog;
            public sealed class Author { public int Id { get; set; } public string Name { get; set; } = ""; }
            public sealed class Post { public int Id { get; set; } public string Title { get; set; } = ""; public Author Writer { get; set; } = null!; public Author Editor { get; set; } = null!; }
            public sealed class BlogContext(DbContextOptions<BlogContext> options) : DbContext(options)
            {
                public DbSet<Author> Authors => Set<Author>();
                public DbSet<Post> Posts => Set<Post>();
            }
            """;
        var result = Run(model, Factories(AuthorFactory + PostFactory));
        var diagnostic = Single(result, "LN265");
        Assert.Contains("(Writer, Editor)", diagnostic.GetMessage());
        Assert.DoesNotContain("HasPosts", result.Generated);
        // The belongs-to side is not ambiguous: one method per navigation.
        Assert.Contains("ForWriter(", result.Generated);
        Assert.Contains("ForEditor(", result.Generated);
        Assert.Empty(result.CompileErrors);
    }

    [Fact]
    public void LN266_AMemberTheUserDeclared_IsNotGenerated()
    {
        var result = Run(Model, Factories(AuthorFactory + """
            public sealed partial class PostFactory : Factory<Post, PostFactory>
            {
                protected override void Definition(Post p, FactoryContext f) { }
                public PostFactory ForAuthor() => ForAuthor(AuthorFactory.New().State(a => a.Name = "Default"));
            }
            """));
        Assert.Equal("'PostFactory' already declares 'ForAuthor()', so the generated 'ForAuthor()' is skipped", Single(result, "LN266").GetMessage());
        Assert.Empty(result.CompileErrors);
        Assert.Contains("ForAuthor(global::Blog.Author parent)", result.Generated);
    }

    [Fact]
    public void LN267_AModelInSeveralContexts_HasNoDefaultContext()
    {
        var result = Run(Model + """

            public sealed class ReportingContext(DbContextOptions<ReportingContext> options) : DbContext(options) { public DbSet<Author> Authors => Set<Author>(); }
            """, Factories(AuthorFactory));
        Assert.Contains("BlogContext", Single(result, "LN267").GetMessage());
        Assert.DoesNotContain("ResolveContext", result.Generated);
        Assert.Empty(result.CompileErrors);
    }

    [Theory]
    [InlineData("public static class Outer { public sealed partial class AuthorFactory : Factory<Author, AuthorFactory> { protected override void Definition(Author a, FactoryContext f) { } } }", "top-level")]
    [InlineData("public abstract partial class AuthorFactory : Factory<Author, AuthorFactory> { protected override void Definition(Author a, FactoryContext f) { } }", "abstract")]
    [InlineData("public sealed partial class AuthorFactory : Factory<Author, AuthorFactory> { public AuthorFactory(int seed) { } protected override void Definition(Author a, FactoryContext f) { } }", "parameterless")]
    public void LN268_TheFactoryMustBeATopLevelClassWithAParameterlessConstructor(string factory, string reason)
    {
        var result = Run(Model, Factories(factory));
        var diagnostic = Single(result, "LN268");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(reason, diagnostic.GetMessage());
    }

    [Fact]
    public void Diagnostics_StayInTheirRange()
    {
        var ids = typeof(FactoryGenerator).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Where(static f => f.FieldType == typeof(DiagnosticDescriptor))
            .Select(static f => ((DiagnosticDescriptor)f.GetValue(null)!).Id)
            .ToList();
        Assert.Equal(9, ids.Count);
        Assert.All(ids, id => Assert.InRange(int.Parse(id[2..]), 260, 279));
    }
}
