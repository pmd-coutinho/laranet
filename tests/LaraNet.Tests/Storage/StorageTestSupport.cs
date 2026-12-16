using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using LaraNet.Storage;
using LaraNet.Storage.S3;

namespace LaraNet.Tests.Storage;

internal static class StorageTestSupport
{
    public static string MinioEndpoint =>
        Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_ENDPOINT") ?? "http://127.0.0.1:19700";

    public static string MinioKey =>
        Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_KEY") ?? "minioadmin";

    public static string MinioSecret =>
        Environment.GetEnvironmentVariable("LARANET_TEST_MINIO_SECRET") ?? "minioadmin";

    public static string CreateTempDir(string prefix = "laranet-m20-")
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on temp dirs.
        }
    }

    public static async Task<MinioTestBucket> CreateMinioBucketAsync(string? rootPrefix = null, bool throwOnError = false)
    {
        var bucketName = "m20-" + Guid.NewGuid().ToString("N")[..12];
        var config = new AmazonS3Config
        {
            ServiceURL = MinioEndpoint,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            UseHttp = MinioEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
        };
        var client = new AmazonS3Client(new BasicAWSCredentials(MinioKey, MinioSecret), config);
        await client.PutBucketAsync(new PutBucketRequest { BucketName = bucketName });

        var options = new S3DiskOptions
        {
            Key = MinioKey,
            Secret = MinioSecret,
            Region = "us-east-1",
            Bucket = bucketName,
            Endpoint = MinioEndpoint,
            UsePathStyleEndpoint = true,
            Root = rootPrefix,
            Throw = throwOnError,
        };
        var disk = new S3Disk("s3", options, client);
        return new MinioTestBucket(bucketName, client, options, disk);
    }
}

internal sealed class MinioTestBucket(string bucket, AmazonS3Client client, S3DiskOptions options, S3Disk disk) : IAsyncDisposable
{
    public string Bucket => bucket;
    public AmazonS3Client Client => client;
    public S3DiskOptions Options => options;
    public S3Disk Disk => disk;

    /// <summary>
    /// Empties and deletes the test bucket (objects, then unfinished multipart uploads). A failure is thrown, never
    /// swallowed, so a leaked bucket fails the test that made it.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            string? token = null;
            do
            {
                var list = await client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = bucket,
                    ContinuationToken = token,
                });
                if (list.S3Objects is { Count: > 0 })
                {
                    var deleted = await client.DeleteObjectsAsync(new DeleteObjectsRequest
                    {
                        BucketName = bucket,
                        Objects = list.S3Objects.Select(o => new KeyVersion { Key = o.Key }).ToList(),
                    });
                    if (deleted.DeleteErrors is { Count: > 0 } errors)
                        throw new InvalidOperationException($"Could not delete {errors.Count} object(s) from test bucket '{bucket}': {errors[0].Key} {errors[0].Code}");
                }
                token = list.IsTruncated == true ? list.NextContinuationToken : null;
            } while (token is not null);

            var uploads = await client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket });
            foreach (var upload in uploads.MultipartUploads ?? [])
                await client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucket, Key = upload.Key, UploadId = upload.UploadId });

            await client.DeleteBucketAsync(bucket);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Cleanup of MinIO test bucket '{bucket}' failed; it may be left behind on {StorageTestSupport.MinioEndpoint}.", ex);
        }
        finally
        {
            disk.Dispose();
            client.Dispose();
        }
    }
}
