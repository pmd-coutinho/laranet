using System.Net;
using System.Text;
using LaraNet.Storage;
using Xunit;

namespace LaraNet.Tests.Storage;

public sealed class S3DiskMinioM20Tests
{
    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Crud_Copy_Move_Prepend_Append_Listings_And_Metadata()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        var disk = env.Disk;

        Assert.True(await disk.MissingAsync("a.txt"));
        Assert.True(await disk.PutAsync("a.txt", "hello minio"));
        Assert.True(await disk.ExistsAsync("a.txt"));
        Assert.True(await disk.FileExistsAsync("a.txt"));
        Assert.Equal("hello minio", await disk.GetStringAsync("a.txt"));
        Assert.Equal(11, await disk.SizeAsync("a.txt"));
        Assert.True(await disk.LastModifiedAsync("a.txt") > 1_700_000_000);
        Assert.Equal("text/plain", await disk.MimeTypeAsync("a.txt"));
        Assert.NotNull(await disk.ChecksumAsync("a.txt", "sha256"));

        await disk.PrependAsync("a.txt", "top");
        await disk.AppendAsync("a.txt", "bottom");
        Assert.Equal("top\nhello minio\nbottom", await disk.GetStringAsync("a.txt"));

        Assert.True(await disk.CopyAsync("a.txt", "dir/sub/copy.txt"));
        Assert.True(await disk.FileExistsAsync("dir/sub/copy.txt"));
        Assert.True(await disk.DirectoryExistsAsync("dir/sub"));

        Assert.True(await disk.MoveAsync("dir/sub/copy.txt", "dir/moved.txt"));
        Assert.True(await disk.FileMissingAsync("dir/sub/copy.txt"));
        Assert.True(await disk.FileExistsAsync("dir/moved.txt"));

        await disk.PutAsync("dir/nested/deep.txt", "deep");
        Assert.Equal(["a.txt"], await disk.FilesAsync());
        Assert.Equal(["a.txt", "dir/moved.txt", "dir/nested/deep.txt"], await disk.AllFilesAsync());
        Assert.Equal(["dir"], await disk.DirectoriesAsync());
        Assert.Equal(["dir", "dir/nested"], await disk.AllDirectoriesAsync());

        Assert.True(await disk.DeleteDirectoryAsync("dir"));
        Assert.Equal(["a.txt"], await disk.AllFilesAsync());

        var readBack = await disk.ReadAndDeleteAsync("a.txt");
        Assert.NotNull(readBack);
        Assert.True(await disk.MissingAsync("a.txt"));
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task Presigned_TemporaryUrl_And_TemporaryUploadUrl_WorkAgainstMinio()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync();
        var disk = env.Disk;
        using var http = new HttpClient();

        // Presigned PUT upload
        var upload = disk.TemporaryUploadUrl("uploads/presigned.txt", DateTimeOffset.UtcNow.AddMinutes(5),
            new Dictionary<string, string> { ["Content-Type"] = "text/plain" });
        Assert.Contains("X-Amz-Signature=", upload.Url);

        using var putContent = new ByteArrayContent(Encoding.UTF8.GetBytes("uploaded via presigned url"));
        putContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        using var putReq = new HttpRequestMessage(HttpMethod.Put, upload.Url)
        {
            Content = putContent,
        };
        var putResp = await http.SendAsync(putReq);
        Assert.True(putResp.IsSuccessStatusCode, $"Presigned PUT failed: {(int)putResp.StatusCode} {await putResp.Content.ReadAsStringAsync()}");
        Assert.Equal("uploaded via presigned url", await disk.GetStringAsync("uploads/presigned.txt"));

        // Presigned GET download
        var downloadUrl = disk.TemporaryUrl("uploads/presigned.txt", DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Contains("X-Amz-Signature=", downloadUrl);

        var getResp = await http.GetAsync(downloadUrl);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal("uploaded via presigned url", await getResp.Content.ReadAsStringAsync());

        // Url shape
        Assert.Equal($"{StorageTestSupport.MinioEndpoint}/{env.Bucket}/uploads/presigned.txt", disk.Url("uploads/presigned.txt"));
    }

    [Trait("Category", "MinIO")]
    [Fact]
    public async Task RootPrefix_And_Visibility_WorkOnMinio()
    {
        await using var env = await StorageTestSupport.CreateMinioBucketAsync(rootPrefix: "tenant-1");
        var disk = env.Disk;

        await disk.PutAsync("photo.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], StorageWriteOptions.Private);
        Assert.Equal("tenant-1/photo.png", disk.Path("photo.png"));
        Assert.Equal(["photo.png"], await disk.AllFilesAsync());

        // MinIO supports PutObjectAcl/GetObjectAcl on objects.
        await disk.SetVisibilityAsync("photo.png", StorageVisibility.Private);
        Assert.Equal(StorageVisibility.Private, await disk.GetVisibilityAsync("photo.png"));
    }
}
