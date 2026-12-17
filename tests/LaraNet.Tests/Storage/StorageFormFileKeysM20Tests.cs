using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using RuleSet = LaraNet.Core.Validation.RuleSet;

namespace LaraNet.Tests.Storage;

public sealed record FileKeysArrayRequest(IFormFile[] Photos) : IFormRequest
{
    public RuleSet Rules() => new() { ["photos"] = "required|array", ["photos.*"] = "file" };
}

public sealed record FileKeysImageRequest(IReadOnlyList<ValidationFile> Photos) : IFormRequest
{
    public RuleSet Rules() => new() { ["photos"] = "required|array", ["photos.*"] = "image" };
}

public sealed record FileKeysSingleRequest(IFormFile Avatar) : IFormRequest
{
    public RuleSet Rules() => new() { ["avatar"] = "required|file" };
}

public sealed record FileKeysOptionalSingleRequest(IFormFile? Avatar) : IFormRequest
{
    public RuleSet Rules() => new() { ["avatar"] = "nullable|file" };
}

public sealed class FileKeysController
{
    [Post("/file-keys/optional")]
    public Response Optional([FromBody] FileKeysOptionalSingleRequest r) => Response.Text(r.Avatar?.FileName ?? "none", 201);

    [Post("/file-keys/array")]
    public Response Array([FromBody] FileKeysArrayRequest r)
        => Response.Text(string.Join(",", r.Photos.Select(static p => p.FileName)), 201);

    [Post("/file-keys/image")]
    public Response Image([FromBody] FileKeysImageRequest r)
        => Response.Text(string.Join(",", r.Photos.Select(static p => p.ClientOriginalName)), 201);

    [Post("/file-keys/single")]
    public Response Single([FromBody] FileKeysSingleRequest r) => Response.Text(r.Avatar.FileName, 201);
}

/// <summary>
/// Follow-up review finding 2: uploaded files bind under the keys PHP's <c>$_FILES</c> (and so Laravel's
/// <c>$request->file()</c>) gives them. The expected values were recorded from PHP 8.4 and Laravel 12 with the same
/// multipart bodies: conformance/m20-laravel/recorded/form-files.txt, made by record-form-files.sh. Where LaraNet
/// differs on purpose (nested names, a plain key against an array rule, empty file inputs) see D18 in
/// docs/parity/storage.md.
/// </summary>
public sealed class StorageFormFileKeysM20Tests
{
    private static TestApplication App() => TestApplication.Create(Application.Configure()
        .WithServices(s =>
        {
            s.AddWeb();
            s.AddTransient<FileKeysController>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Post("/file-keys/array", GeneratedDispatchers.FileKeysController_Array);
            router.Post("/file-keys/image", GeneratedDispatchers.FileKeysController_Image);
            router.Post("/file-keys/single", GeneratedDispatchers.FileKeysController_Single);
            router.Post("/file-keys/optional", GeneratedDispatchers.FileKeysController_Optional);
        })));

    private static TestFile F(string field, string name) => new(field, name, Encoding.UTF8.GetBytes("x" + name), "text/plain");

    private static TestFile Png(string field, string name) => UploadedFileFake.Image(name, 4, 4).ToTestFile(field);

    private static TestFile NotImage(string field, string name) => UploadedFileFake.CreateWithContent(name, "not an image").ToTestFile(field);

    private static Task<TestResponse> Post(TestApplication app, string uri, params TestFile[] files)
        => app.PostMultipartAsync(uri, [], files);

    // F1: photos, photos[], photos, PHOTOS[]. PHP: the plain photos replaces the array, and PHOTOS[] is another field.
    [Fact]
    public async Task F1_PlainKeyReplacesTheArray_AndNamesAreCaseSensitive()
    {
        await using var app = App();
        var response = await Post(app, "/file-keys/array", F("photos", "1.txt"), F("photos[]", "2.txt"), F("photos", "3.txt"), F("PHOTOS[]", "4.txt"));
        response.AssertStatus(201);
        Assert.Equal("3.txt", response.Content);
    }

    // F2: indexed and associative keys bind in PHP's array order; none is dropped.
    [Theory]
    [InlineData("photos[0]", "photos[1]", "a.txt,b.txt")]
    [InlineData("photos[]", "photos[1]", "a.txt,b.txt")]
    [InlineData("photos[1]", "photos[]", "a.txt,b.txt")]
    [InlineData("photos[a]", "photos[b]", "a.txt,b.txt")]
    [InlineData("photos[0]", "photos[0]", "b.txt")]
    [InlineData("photos[]", "photos", "b.txt")]
    [InlineData("photos", "photos[]", "b.txt")]
    [InlineData("photos", "photos", "b.txt")]
    public async Task F2_IndexedAndAssociativeKeys_BindAsPhpBuildsTheArray(string first, string second, string bound)
    {
        await using var app = App();
        var response = await Post(app, "/file-keys/array", F(first, "a.txt"), F(second, "b.txt"));
        response.AssertStatus(201);
        Assert.Equal(bound, response.Content);
    }

    // F2: a name nested deeper than one bracket cannot be held by a flat collection: 422 naming the part, never a drop.
    [Theory]
    [InlineData("photos[][x]")]
    [InlineData("photos[a][b]")]
    public async Task F2_DeeperNames_Are422NamingThePart(string name)
    {
        await using var app = App();
        var alone = await Post(app, "/file-keys/array", F(name, "a.txt"));
        alone.AssertStatus(422);
        Assert.Contains(name, alone.Content, StringComparison.Ordinal);

        var beside = await Post(app, "/file-keys/array", F("photos[]", "ok.txt"), F(name, "a.txt"));
        beside.AssertStatus(422);
        Assert.Contains(name, beside.Content, StringComparison.Ordinal);
    }

    // Wildcard rules and error keys use PHP's keys, as Laravel's validator reports them.
    [Theory]
    [InlineData("photos[a]", "photos[5]", "photos.a", "photos.5")]
    [InlineData("photos[1]", "photos[]", "photos.1", "photos.2")]
    [InlineData("photos[]", "photos[]", "photos.0", "photos.1")]
    public async Task WildcardErrors_UsePhpKeys(string first, string second, string firstKey, string secondKey)
    {
        await using var app = App();
        var response = await Post(app, "/file-keys/image", NotImage(first, "a.png"), NotImage(second, "b.png"));
        response.AssertStatus(422);
        Assert.Contains($"\"{firstKey}\":[\"The {firstKey} field must be an image.\"]", response.Content, StringComparison.Ordinal);
        Assert.Contains($"\"{secondKey}\":[\"The {secondKey} field must be an image.\"]", response.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WildcardErrors_PointAtTheBadFileOnly()
    {
        await using var app = App();
        var response = await Post(app, "/file-keys/image", Png("photos[1]", "ok.png"), NotImage("photos[]", "bad.png"));
        response.AssertStatus(422);
        Assert.Contains("\"photos.2\"", response.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("\"photos.1\"", response.Content, StringComparison.Ordinal);

        var ok = await Post(app, "/file-keys/image", Png("photos[x]", "x.png"), Png("photos[y]", "y.png"));
        ok.AssertStatus(201);
        Assert.Equal("x.png,y.png", ok.Content);
    }

    // Single files: the last plain part wins, an array is Laravel's "must be a file" 422, names are case-sensitive.
    [Fact]
    public async Task SingleFile_FollowsPhp()
    {
        await using var app = App();
        var twice = await Post(app, "/file-keys/single", F("avatar", "a.txt"), F("avatar", "b.txt"));
        twice.AssertStatus(201);
        Assert.Equal("b.txt", twice.Content);

        var array = await Post(app, "/file-keys/single", F("avatar[]", "a.txt"));
        array.AssertStatus(422);
        Assert.Contains("\"avatar\":[\"The avatar field must be a file.\"]", array.Content, StringComparison.Ordinal);

        var arrayThenPlain = await Post(app, "/file-keys/single", F("avatar[]", "a.txt"), F("avatar", "b.txt"));
        arrayThenPlain.AssertStatus(201);
        Assert.Equal("b.txt", arrayThenPlain.Content);

        var upper = await Post(app, "/file-keys/single", F("AVATAR", "a.txt"));
        upper.AssertStatus(422);
        Assert.Contains("The avatar field is required.", upper.Content, StringComparison.Ordinal);
    }

    // Recheck R1: [] after the largest integer key has no next key. PHP drops the part; here it is a 422 naming it,
    // never a 500, on collection and single-file members alike.
    [Theory]
    [InlineData("/file-keys/array", "photos")]
    [InlineData("/file-keys/image", "photos")]
    [InlineData("/file-keys/single", "avatar")]
    [InlineData("/file-keys/optional", "avatar")]
    public async Task R1_NoNextIntegerKey_Is422NamingThePart(string uri, string key)
    {
        await using var app = App();
        var response = await Post(app, uri, F($"{key}[9223372036854775807]", "a.txt"), F($"{key}[]", "b.txt"));
        response.AssertStatus(422);
        Assert.Contains($"The {key}[] upload cannot be added to the {key} field", response.Content, StringComparison.Ordinal);
    }

    // Recheck R2: a single-file member never drops a nested part silently; Laravel's answer is "must be a file".
    [Theory]
    [InlineData("/file-keys/single")]
    [InlineData("/file-keys/optional")]
    public async Task R2_NestedNameForASingleFile_Is422(string uri)
    {
        await using var app = App();
        var response = await Post(app, uri, F("avatar[x][y]", "a.txt"));
        response.AssertStatus(422);
        Assert.Contains("\"avatar\":[\"The avatar field must be a file.\"]", response.Content, StringComparison.Ordinal);
    }

    // Recheck R3: PHP's multipart reader drops leading whitespace from each index of an upload's name.
    [Fact]
    public async Task R3_WhitespaceBeforeAnIndex_IsDroppedAsPhpDoes()
    {
        await using var app = App();
        var keyed = await Post(app, "/file-keys/image", NotImage("photos[ 1]", "a.png"), NotImage("photos[\t2]", "b.png"));
        keyed.AssertStatus(422);
        Assert.Contains("\"photos.1\"", keyed.Content, StringComparison.Ordinal);
        Assert.Contains("\"photos.2\"", keyed.Content, StringComparison.Ordinal);

        var appended = await Post(app, "/file-keys/array", F("photos[ ]", "a.txt"), F("photos[ ]", "b.txt"));
        appended.AssertStatus(201);
        Assert.Equal("a.txt,b.txt", appended.Content);
    }

    // Recheck R3: PHP skips an upload whose name is malformed; here it is a 422 naming the part, never a drop.
    [Theory]
    [InlineData("photos[a]x")]
    [InlineData("photos[a]]")]
    [InlineData("photos[[a]")]
    [InlineData("photos[")]
    public async Task R3_MalformedNames_Are422NamingThePart(string name)
    {
        await using var app = App();
        var response = await Post(app, "/file-keys/array", F("photos[]", "ok.txt"), F(name, "a.txt"));
        response.AssertStatus(422);
        Assert.Contains($"The {name} upload has a malformed name for the photos field", response.Content, StringComparison.Ordinal);
    }
}
