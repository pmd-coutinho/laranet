using System.Collections.Immutable;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using LaraNet.Generators;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis;
using RuleSet = LaraNet.Core.Validation.RuleSet;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed record MixedUploadRequest(string Title, ValidationFile Document, IFormFile Thumbnail) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string",
        ["document"] = "required|file|mimes:pdf",
        ["thumbnail"] = "required|image",
    };
}

public sealed class MixedUploadController
{
    [Post("/mixed-upload")]
    public Response Store([FromBody] MixedUploadRequest payload)
        => Response.Text($"{payload.Title}:{payload.Document.Size}:{payload.Thumbnail.Length}", 201);
}

/// <summary>
/// Review finding 34: file members bind from multipart on form requests, the M9 limits apply, and a collection of
/// files, which the binder cannot bind, is a build error (LN300) instead of a silent fallback to JSON and a 415.
/// </summary>
public sealed class StorageFormBindingM20Tests
{
    private static TestApplication App(long? maxFileBytes = null) => TestApplication.Create(Application.Configure()
        .WithServices(s =>
        {
            s.AddWeb(o =>
            {
                if (maxFileBytes is { } max)
                    o.MaxFileBytes = max;
            });
            s.AddTransient<MixedUploadController>();
        })
        .WithRoutes(r => r.Map(router => router.Post("/mixed-upload", GeneratedDispatchers.MixedUploadController_Store))));

    private static TestFile Pdf(int size = 64)
    {
        var bytes = new byte[size];
        "%PDF-1.4\n"u8.CopyTo(bytes);
        return new TestFile("document", "doc.pdf", bytes, "application/pdf");
    }

    private static TestFile Thumb() => UploadedFileFake.Image("t.png", 4, 4).ToTestFile("thumbnail");

    [Fact]
    public async Task Finding34_MixedValidationFileAndIFormFile_Bind()
    {
        await using var app = App();
        var ok = await app.PostMultipartAsync("/mixed-upload", new Dictionary<string, string> { ["title"] = "T" }, [Pdf(), Thumb()]);
        ok.AssertStatus(201);
        Assert.StartsWith("T:64:", ok.Content);
    }

    [Fact]
    public async Task Finding34_DuplicateScalar_MissingFile_AndNonImage_Are422()
    {
        await using var app = App();
        (await app.PostMultipartAsync("/mixed-upload", [new("title", "a"), new("title", "b")], [Pdf(), Thumb()])).AssertStatus(422);
        (await app.PostMultipartAsync("/mixed-upload", new Dictionary<string, string> { ["title"] = "T" }, [Pdf()])).AssertStatus(422);
        var notImage = UploadedFileFake.CreateWithContent("t.png", "text").ToTestFile("thumbnail");
        (await app.PostMultipartAsync("/mixed-upload", new Dictionary<string, string> { ["title"] = "T" }, [Pdf(), notImage])).AssertStatus(422);
    }

    [Fact]
    public async Task Finding34_FileAboveTheConfiguredCap_Is413()
    {
        await using var app = App(maxFileBytes: 500);
        (await app.PostMultipartAsync("/mixed-upload", new Dictionary<string, string> { ["title"] = "T" }, [Pdf(501), Thumb()])).AssertStatus(413);
        (await app.PostMultipartAsync("/mixed-upload", new Dictionary<string, string> { ["title"] = "T" }, [Pdf(400), Thumb()])).AssertStatus(201);
    }

    [Theory]
    [InlineData("IFormFile[]")]
    [InlineData("List<IFormFile>")]
    [InlineData("IReadOnlyList<ValidationFile>")]
    [InlineData("IFormFileCollection")]
    public void Finding34_FileCollections_AreReportedAsLN300(string memberType)
    {
        var diagnostics = RunGenerator($$"""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record GalleryUpload(string Title, {{memberType}} Photos) : IFormRequest
            {
                public RuleSet Rules() => new();
            }

            public sealed class GalleryController
            {
                [Post("/gallery")]
                public Response Store([FromBody] GalleryUpload upload) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics, static d => d.Id == "LN300");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Photos", diagnostic.GetMessage());
        Assert.Contains("GalleryController.Store", diagnostic.GetMessage());
    }

    [Fact]
    public void Finding34_SingleFileMembers_HaveNoDiagnostic()
    {
        var diagnostics = RunGenerator("""
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record OneUpload(string Title, IFormFile Photo, ValidationFile? Extra) : IFormRequest
            {
                public RuleSet Rules() => new();
            }

            public sealed class OneController
            {
                [Post("/one")]
                public Response Store([FromBody] OneUpload upload) => Response.Text("ok");
            }
            """);
        Assert.DoesNotContain(diagnostics, static d => d.Id.StartsWith("LN", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error);
    }

    private static ImmutableArray<Diagnostic> RunGenerator(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location))
            .Append(TestMetadataReferences.FromFile(typeof(IFormFile).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M20Forms",
            [CSharpSyntaxTree.ParseText(code, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        return diagnostics;
    }
}
