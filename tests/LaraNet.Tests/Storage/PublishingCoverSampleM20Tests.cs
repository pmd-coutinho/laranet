extern alias Sample;

using System.Net;
using Amazon.S3.Model;
using LaraNet.Core.Hosting;
using LaraNet.Storage;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Publishing.Data;
using Xunit;
using ApiRoutes = Sample::Publishing.App.Routes.ApiRoutes;
using AppServiceProvider = Sample::Publishing.App.App.Providers.AppServiceProvider;

namespace LaraNet.Tests.Storage;

/// <summary>
/// Review findings 14 and 15: the Publishing sample's cover upload is author-only, names the file from its bytes,
/// keeps exactly one variant, and the URL it advertises answers an anonymous GET from a fresh app on both the
/// local public disk (through the storage:link the sample makes at boot) and MinIO (through a public-read bucket
/// policy, since LaraNet sends no ACLs by default).
/// </summary>
[Collection("PostgresM1")]
public sealed class PublishingCoverSampleM20Tests : IAsyncLifetime
{
    private PostTestSchema _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(
            Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
            ?? "Host=127.0.0.1;Port=5432;Database=laranet_test");
        await PostDatabaseInitializer.ResetAndSeedAsync(_schema.ConnectionString);
    }

    public Task DisposeAsync() => _schema.DisposeAsync().AsTask();

    private TestApplication App() => TestApplication.Create(Application.Configure()
        .WithProviders(p => p.Add(new AppServiceProvider(_schema.ConnectionString)))
        .WithServices(s => s.AddSingleton(new AuthorTokenAuthenticator()))
        .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, useDataHelpers: false))));

    private static KeyValuePair<string, string>[] As(int author) => [new("Authorization", $"Bearer {AuthorTokens.ForAuthor(author)}")];

    private static byte[] Bytes(TestFile file) => file.Content;

    [Fact]
    public async Task Finding14_15_CoverUpload_IsAuthorOnly_ContentNamed_AndItsUrlWorksAnonymously()
    {
        await using var app = App();
        const string Upload = "/api/v1/posts/draft-welcome/cover";

        // Disguised as HTML, but the bytes are a PNG.
        var png = UploadedFileFake.Image("cover.png", 64, 32);
        var disguised = UploadedFileFake.CreateWithContent("cover.html", Bytes(png.ToTestFile()), "text/html").ToTestFile("cover");

        (await app.PostMultipartAsync(Upload, [], [disguised])).AssertStatus(401);
        (await app.PostMultipartAsync(Upload, [], [disguised], As(2))).AssertStatus(403);
        (await app.PostMultipartAsync("/api/v1/posts/no-such-post/cover", [], [disguised], As(1))).AssertStatus(404);
        var notAnImage = UploadedFileFake.CreateWithContent("cover.png", "plain text").ToTestFile("cover");
        (await app.PostMultipartAsync(Upload, [], [notAnImage], As(1))).AssertStatus(422);

        var stored = (await app.PostMultipartAsync(Upload, [], [disguised], As(1))).AssertStatus(201);
        stored.AssertJsonPath("path", "covers/draft-welcome.png").AssertJsonPath("url", "/storage/covers/draft-welcome.png");

        // The advertised URL, anonymously, from this fresh app: served through public/storage.
        var anonymous = await app.WithoutToken().GetAsync("/storage/covers/draft-welcome.png");
        anonymous.AssertOk();
        Assert.Equal("image/png", anonymous.Header("Content-Type"));
        Assert.Equal(Bytes(disguised), anonymous.Body);

        // A JPEG replaces the PNG: the stale variant is gone and Show returns the new type.
        var jpeg = new TestFile("cover", "photo.png", UploadedFileFake.Image("photo.jpg", 20, 10).ToTestFile().Content, "image/png");
        var replaced = (await app.PostMultipartAsync(Upload, [], [jpeg], As(1))).AssertStatus(201);
        replaced.AssertJsonPath("path", "covers/draft-welcome.jpg");
        (await app.GetAsync("/storage/covers/draft-welcome.png")).AssertNotFound();
        var show = (await app.GetAsync(Upload)).AssertOk();
        Assert.Equal("image/jpeg", show.Header("Content-Type"));
        (await app.GetAsync("/storage/covers/draft-welcome.jpg")).AssertOk();
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Finding15_OnMinio_TheAdvertisedUrlAnswersAnAnonymousGet()
    {
        await using var app = App();
        await using var minio = await StorageTestSupport.CreateMinioBucketAsync();
        await minio.Client.PutBucketPolicyAsync(new PutBucketPolicyRequest
        {
            BucketName = minio.Bucket,
            Policy = $$"""{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":{"AWS":["*"]},"Action":["s3:GetObject"],"Resource":["arn:aws:s3:::{{minio.Bucket}}/covers/*"]}]}""",
        });
        app.Services.GetRequiredService<IStorageManager>().Set("public", minio.Disk);

        var png = UploadedFileFake.Image("banner.png", 40, 20).ToTestFile("cover");
        var stored = (await app.PostMultipartAsync("/api/v1/posts/draft-welcome/cover", [], [png], As(1))).AssertStatus(201);
        var url = stored.Json("url")!.ToString();
        Assert.Equal($"{StorageTestSupport.MinioEndpoint}/{minio.Bucket}/covers/draft-welcome.png", url);

        using var anonymous = new HttpClient();
        using var response = await anonymous.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(png.Content, await response.Content.ReadAsByteArrayAsync());

        // Anything outside the policy stays private.
        await minio.Disk.PutAsync("private/secret.txt", "secret");
        using var denied = await anonymous.GetAsync($"{StorageTestSupport.MinioEndpoint}/{minio.Bucket}/private/secret.txt");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }
}
