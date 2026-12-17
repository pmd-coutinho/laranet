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

public sealed record GalleryUploadRequest(
    string Title,
    ValidationFile[] Photos,
    IFormFile[]? Attachments,
    IFormFileCollection? Extras) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string",
        ["photos"] = "required|array|min:1|max:3",
        ["photos.*"] = "required|image",
        ["attachments"] = "nullable|array|max:2",
        ["attachments.*"] = "file|mimes:pdf",
    };
}

public sealed record ListUploadRequest(
    List<IFormFile> Files,
    IReadOnlyList<ValidationFile> Docs) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["files"] = "required|array|min:1",
        ["docs"] = "required|array|min:1",
    };
}

public sealed class GalleryUploadController
{
    [Post("/gallery-upload")]
    public Response Store([FromBody] GalleryUploadRequest payload)
    {
        var names = string.Join(",", payload.Photos.Select(static p => p.ClientOriginalName));
        var attCount = payload.Attachments?.Length ?? -1;
        var extraCount = payload.Extras?.Count ?? -1;
        return Response.Text($"{payload.Title}:{names}:{attCount}:{extraCount}", 201);
    }

    [Post("/list-upload")]
    public Response StoreLists([FromBody] ListUploadRequest payload)
        => Response.Text($"{payload.Files.Count}:{payload.Docs.Count}", 201);
}

/// <summary>
/// Form-request file binding: single files and supported file collections bind from multipart/form-data under M9's
/// limits and M15's validation rules; unsupported file collections report LN300 and file-bearing requests with
/// unsupported sibling members surface their blocking diagnostic instead of falling back to JSON (415).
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
            s.AddTransient<GalleryUploadController>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Post("/mixed-upload", GeneratedDispatchers.MixedUploadController_Store);
            router.Post("/gallery-upload", GeneratedDispatchers.GalleryUploadController_Store);
            router.Post("/list-upload", GeneratedDispatchers.GalleryUploadController_StoreLists);
        })));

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

    [Fact]
    public async Task FileArrays_BindBracketKeys_PreserveOrder_AndValidateWildcards()
    {
        await using var app = App();
        var p1 = UploadedFileFake.Image("first.png", 4, 4).ToTestFile("photos[]");
        var p2 = UploadedFileFake.Image("second.png", 4, 4).ToTestFile("photos[]");
        var a1 = new TestFile("attachments[]", "a.pdf", "%PDF-1.4\n"u8.ToArray(), "application/pdf");
        var e1 = UploadedFileFake.CreateWithContent("e1.txt", "one").ToTestFile("extras[]");
        var e2 = UploadedFileFake.CreateWithContent("e2.txt", "two").ToTestFile("extras[]");

        var ok = await app.PostMultipartAsync("/gallery-upload", new Dictionary<string, string> { ["title"] = "Trip" }, [p1, p2, a1, e1, e2]);
        ok.AssertStatus(201);
        Assert.Equal("Trip:first.png,second.png:1:2", ok.Content);

        // Nullable optional file arrays bind as null when omitted.
        var minimal = await app.PostMultipartAsync("/gallery-upload", new Dictionary<string, string> { ["title"] = "Solo" }, [p1]);
        minimal.AssertStatus(201);
        Assert.Equal("Solo:first.png:-1:-1", minimal.Content);

        // Missing required non-nullable file array -> 422.
        (await app.PostMultipartAsync("/gallery-upload", new Dictionary<string, string> { ["title"] = "Empty" }, [])).AssertStatus(422);

        // Exceeding max:3 -> 422.
        var p3 = UploadedFileFake.Image("third.png", 4, 4).ToTestFile("photos[]");
        var p4 = UploadedFileFake.Image("fourth.png", 4, 4).ToTestFile("photos[]");
        (await app.PostMultipartAsync("/gallery-upload", new Dictionary<string, string> { ["title"] = "TooMany" }, [p1, p2, p3, p4])).AssertStatus(422);

        // Invalid second element fails photos.* -> 422.
        var notImage = UploadedFileFake.CreateWithContent("bad.png", "not an image").ToTestFile("photos[]");
        var bad = await app.PostMultipartAsync("/gallery-upload", new Dictionary<string, string> { ["title"] = "Bad" }, [p1, notImage]);
        bad.AssertStatus(422);
        Assert.Contains("\"photos.1\"", bad.Content, StringComparison.Ordinal);

        // A plain repeated key keeps the last file, as PHP's $_FILES does.
        var plain1 = UploadedFileFake.Image("first.png", 4, 4).ToTestFile("photos");
        var plain2 = UploadedFileFake.Image("second.png", 4, 4).ToTestFile("photos");
        var plain = await app.PostMultipartAsync("/gallery-upload", new Dictionary<string, string> { ["title"] = "Plain" }, [plain1, plain2]);
        plain.AssertStatus(201);
        Assert.Equal("Plain:second.png:-1:-1", plain.Content);
    }

    [Fact]
    public async Task FileLists_AndReadOnlyLists_BindAndRespectMaxFileBytesCap()
    {
        await using var app = App(maxFileBytes: 1024);
        var f1 = UploadedFileFake.CreateWithContent("a.txt", "hello").ToTestFile("files[]");
        var f2 = UploadedFileFake.CreateWithContent("b.txt", "world").ToTestFile("files[]");
        var d1 = new TestFile("docs", "d1.pdf", "%PDF-1.4\n"u8.ToArray(), "application/pdf");

        var ok = await app.PostMultipartAsync("/list-upload", [], [f1, f2, d1]);
        ok.AssertStatus(201);
        Assert.Equal("2:1", ok.Content);

        // Names are case-sensitive, as in PHP: FILES[] is another field, so it is not bound to files.
        var upper = UploadedFileFake.CreateWithContent("c.txt", "upper").ToTestFile("FILES[]");
        var cased = await app.PostMultipartAsync("/list-upload", [], [f1, upper, d1]);
        cased.AssertStatus(201);
        Assert.Equal("1:1", cased.Content);

        // Non-multipart request to a file-collection endpoint is 415.
        (await app.PostJsonAsync("/list-upload", "{}")).AssertStatus(415);

        var huge = new TestFile("files", "big.bin", new byte[1200], "application/octet-stream");
        (await app.PostMultipartAsync("/list-upload", [], [huge, d1])).AssertStatus(413);
    }

    [Theory]
    [InlineData("Dictionary<string, IFormFile>")]
    [InlineData("HashSet<IFormFile>")]
    [InlineData("IFormFile[][]")]
    [InlineData("IFormFile?[]")]
    [InlineData("ValidationFile?[]")]
    [InlineData("List<IFormFile?>")]
    [InlineData("FormFileCollection")]
    [InlineData("CustomFileList")]
    public void Finding34_UnsupportedFileCollections_AreReportedAsLN300(string memberType)
    {
        var diagnostics = RunGenerator($$"""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed class CustomFileList : List<IFormFile> { }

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
    public void ConstructorOnly_UnsupportedFileCollection_ReportsLN300()
    {
        var diagnostics = RunGenerator("""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed class CtorOnlyUpload : IFormRequest
            {
                public CtorOnlyUpload(List<IFormFile?> photos) { }
                public RuleSet Rules() => new();
            }

            public sealed class CtorOnlyController
            {
                [Post("/ctor-only")]
                public Response Store([FromBody] CtorOnlyUpload upload) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics, static d => d.Id == "LN300");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("photos", diagnostic.GetMessage());
    }

    [Fact]
    public void FileRequest_WithUnsupportedSiblingMember_ReportsBlockingDiagnosticInsteadOfSilentJsonFallback()
    {
        var diagnostics = RunGenerator("""
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record UploadWithTags(IFormFile[] Photos, string[] Tags) : IFormRequest
            {
                public RuleSet Rules() => new();
            }

            public sealed class TagsController
            {
                [Post("/tags")]
                public Response Store([FromBody] UploadWithTags upload) => Response.Text("ok");
            }
            """);

        var diagnostic = Assert.Single(diagnostics, static d => d.Id == "LN016");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Tags", diagnostic.GetMessage());
    }

    // Follow-up finding 6: LN300 no longer hides the other blocking diagnostics, and fires once per member.
    [Fact]
    public void LN300_KeepsSiblingDiagnostics_AndDropsOnlyTheRepeatOfItsOwnMember()
    {
        var diagnostics = RunGenerator("""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record SetAndTags(HashSet<IFormFile> Photos, string[] Tags) : IFormRequest
            {
                public RuleSet Rules() => new();
            }

            public sealed class SetAndTagsController
            {
                [Post("/set-and-tags")]
                public Response Store([FromBody] SetAndTags upload) => Response.Text("ok");
            }
            """);

        Assert.Contains("Photos", Assert.Single(diagnostics, static d => d.Id == "LN300").GetMessage());
        Assert.Contains("Tags", Assert.Single(diagnostics, static d => d.Id == "LN016").GetMessage());
    }

    [Fact]
    public void LN300_IsReportedOncePerMember_AndKeepsLN015()
    {
        var diagnostics = RunGenerator("""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed class TwoCtors : IFormRequest
            {
                public TwoCtors(HashSet<IFormFile> photos) { }
                public TwoCtors(HashSet<IFormFile> photos, string title) { }
                public RuleSet Rules() => new();
            }

            public sealed class TwoCtorsController
            {
                [Post("/two-ctors")]
                public Response Store([FromBody] TwoCtors upload) => Response.Text("ok");
            }
            """);

        Assert.Single(diagnostics, static d => d.Id == "LN300");
        Assert.Single(diagnostics, static d => d.Id == "LN015");
    }

    [Fact]
    public void LN300_ForANonCollectionWrapper_DoesNotCallItACollection()
    {
        var diagnostics = RunGenerator("""
            using System.Threading.Tasks;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record Wrapped(Task<IFormFile> Photo) : IFormRequest
            {
                public RuleSet Rules() => new();
            }

            public sealed class WrappedController
            {
                [Post("/wrapped")]
                public Response Store([FromBody] Wrapped upload) => Response.Text("ok");
            }
            """);

        var message = Assert.Single(diagnostics, static d => d.Id == "LN300").GetMessage();
        Assert.DoesNotContain("collection of uploaded files", message, StringComparison.Ordinal);
        Assert.Contains("cannot fill with uploaded files", message, StringComparison.Ordinal);
    }

    [Fact]
    public void GetOnlyComputedFileCollection_DoesNotReportLN300()
    {
        var (diagnostics, compilationDiagnostics) = RunGenerators("""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record ComputedUpload(IFormFile Primary, IFormFile? Secondary) : IFormRequest
            {
                public IEnumerable<IFormFile?> All => Secondary is null ? new[] { Primary } : new[] { Primary, Secondary };
                public RuleSet Rules() => new();
            }

            public sealed class ComputedController
            {
                [Post("/computed")]
                public Response Store([FromBody] ComputedUpload upload) => Response.Text("ok");
            }
            """);

        Assert.DoesNotContain(diagnostics, static d => d.Id.StartsWith("LN", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(compilationDiagnostics, static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("IFormFile[]")]
    [InlineData("List<IFormFile>")]
    [InlineData("IList<IFormFile>")]
    [InlineData("ICollection<IFormFile>")]
    [InlineData("IReadOnlyList<IFormFile>")]
    [InlineData("IReadOnlyCollection<IFormFile>")]
    [InlineData("IEnumerable<IFormFile>")]
    [InlineData("IFormFileCollection")]
    [InlineData("ValidationFile[]")]
    [InlineData("List<ValidationFile>")]
    [InlineData("IList<ValidationFile>")]
    [InlineData("ICollection<ValidationFile>")]
    [InlineData("IReadOnlyList<ValidationFile>")]
    [InlineData("IReadOnlyCollection<ValidationFile>")]
    [InlineData("IEnumerable<ValidationFile>")]
    public void SupportedFileCollections_HaveNoDiagnostic(string memberType)
    {
        var (diagnostics, compilationDiagnostics) = RunGenerators($$"""
            using System.Collections.Generic;
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;
            using LaraNet.Core.Validation;
            using Microsoft.AspNetCore.Http;

            public sealed record GalleryUpload(string Title, {{memberType}} Photos) : IFormRequest
            {
                public RuleSet Rules() => new()
                {
                    ["photos"] = "required|array",
                    ["photos.*"] = "file",
                };
            }

            public sealed class GalleryController
            {
                [Post("/gallery")]
                public Response Store([FromBody] GalleryUpload upload) => Response.Text("ok");
            }
            """);

        Assert.DoesNotContain(diagnostics, static d => d.Id.StartsWith("LN", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(compilationDiagnostics, static d => d.Severity == DiagnosticSeverity.Error);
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

    private static ImmutableArray<Diagnostic> RunGenerator(string code) => RunGenerators(code).GeneratorDiagnostics;

    private static (ImmutableArray<Diagnostic> GeneratorDiagnostics, ImmutableArray<Diagnostic> CompilationDiagnostics) RunGenerators(string code)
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
        CSharpGeneratorDriver.Create(
                [new RouteDispatcherGenerator().AsSourceGenerator(), new LaraNet.Generators.Validation.ValidationGenerator().AsSourceGenerator()],
                parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);
        return (diagnostics, outputCompilation.GetDiagnostics());
    }
}
