# File storage

`LaraNet.Storage` brings Laravel 12's file storage abstraction (`Storage` / `FilesystemManager` and `FilesystemAdapter`) to LaraNet, with `local`, `public`, `s3`, `scoped` and `read-only` disks, streaming uploads and downloads, RFC 9110 range responses, signed temporary URLs, `storage:link`, mail attachments and test fakes.

For the method-by-method comparison with Laravel 12, see the [storage parity table](../parity/storage.md) and the [M20 decision record](../decisions/2026-12-16-m20-storage.md).

## Configuration

Register disks in your service provider with one `services.AddStorage(...)` call (a second call throws):

```csharp
services.AddStorage(storage =>
{
    storage.Default = "local";
    storage.DefaultCloud = "s3";

    storage.AddLocal("local", o =>
    {
        o.Root = "storage/app/private";
        o.Serve = true;
    });

    storage.AddPublic("public", o =>
    {
        o.Root = "storage/app/public";
        o.Url = "/storage";
    });

    storage.AddS3("s3", o =>
    {
        o.Key = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        o.Secret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
        o.Region = "us-east-1";
        o.Bucket = "my-bucket";
        o.Endpoint = "http://127.0.0.1:19700"; // MinIO or any S3-compatible service
        o.UsePathStyleEndpoint = true;
        // Optional multipart tuning; the first two defaults are Laravel's (AWS PHP SDK ObjectUploader):
        // o.MultipartThresholdBytes = 16L * 1024 * 1024;   // known lengths from 16 MiB go multipart
        // o.MultipartConcurrency = 3;                       // parts in flight
        // o.MultipartMaxBufferedBytes = 64L * 1024 * 1024;  // pooled part buffers one upload may hold
    });

    storage.AddScoped("avatars", "s3", prefix: "avatars");
    storage.Links["public/storage"] = "storage/app/public";
});
```

Inject `IStorageManager` into controllers, jobs or services. Calls directly on `IStorageManager` go to the default disk; `storage.Disk("public")`, `storage.Drive("s3")`, `storage.Cloud()`, and `storage.Build(config)` select or build other disks.

## Reading, writing and streaming

```csharp
await storage.PutAsync("notes/hello.txt", "Hello LaraNet");
var text = await storage.GetStringAsync("notes/hello.txt");
var bytes = await storage.GetAsync("notes/hello.txt");
var exists = await storage.FileExistsAsync("notes/hello.txt");

await storage.PrependAsync("notes/hello.txt", "Header");
await storage.AppendAsync("notes/hello.txt", "Footer");
await storage.CopyAsync("notes/hello.txt", "notes/backup.txt");
await storage.MoveAsync("notes/backup.txt", "archive/hello.txt");
await storage.DeleteAsync("notes/hello.txt");
```

For large files, use `ReadStreamAsync` and `WriteStreamAsync`; storing an `IFormFile` or `ValidationFile` streams too. None of them buffers the whole file. On S3, the choice between one `PutObject` and a multipart upload is Laravel's. A stream of known length goes multipart from `S3DiskOptions.MultipartThresholdBytes` (16 MiB by default); below that it is one request. A stream of unknown length is read one 5 MiB part at a time: less than 5 MiB in all is one request, and 5 MiB or more is multipart, whatever the threshold. Up to `S3DiskOptions.MultipartConcurrency` parts upload at once (3 by default) while the stream is read into pooled buffers. A 5 MiB part takes an 8 MiB pooled array, so an upload holds at most 32 MiB at the defaults. `S3DiskOptions.MultipartMaxBufferedBytes` (64 MiB by default) caps that memory: as parts grow, fewer are kept in flight, down to one. Raise it together with the concurrency. Parts start at 5 MiB and grow for very large objects. When several parts fail, the `StorageException` holds an `AggregateException` with every failure. SSE-C, requester-pays and expected-owner headers are sent on every part. `GetAsync`, `GetStringAsync`, `JsonAsync` and `ReadAndDeleteAsync` read the whole object.

Local writes go to a temporary file that is renamed over the target, so a failed or cancelled write leaves the old file in place. `AppendAsync` and `PrependAsync` keep bytes as they are. On S3, a concurrent writer makes them fail rather than lose an update.

Paths are relative to the disk. `..`, absolute paths, NUL bytes, Windows roots and look-alike Unicode dots and slashes are rejected. Symbolic links inside a local disk are never followed: a path that reaches one throws `StoragePathTraversalException`.

For JSON files in Native AOT apps, pass a source-generated `JsonTypeInfo<T>`:

```csharp
var config = await storage.JsonAsync("config.json", AppJsonContext.Default.MyConfig);
```

## URLs, signed temporary URLs and responses

```csharp
var publicUrl = storage.Disk("public").Url("covers/post.png");

// Local signed temporary URL: needs Serve = true on the disk and AddSignedUrls(); AddStorage answers it
var signedUrl = storage.Disk("local").TemporaryUrl("private/report.pdf", DateTimeOffset.UtcNow.AddMinutes(10));

// S3 presigned GET & PUT URLs
var s3Get = storage.Disk("s3").TemporaryUrl("reports/q1.pdf", DateTimeOffset.UtcNow.AddMinutes(10));
var s3Put = storage.Disk("s3").TemporaryUploadUrl("uploads/video.mp4", DateTimeOffset.UtcNow.AddMinutes(10));
```

A local temporary URL looks like `/storage/report.pdf?expires=…&signature=…`, the same URL Laravel produces. Only disks registered with `Serve = true` in `AddStorage(...)` and resolved with `storage.Disk(name)` can create one. `AddStorage` fixes each such disk's prefix when the application starts, and only that disk can sign under it and serve it. A URL is served only until it expires, and never for longer than `MaxTemporaryUrlLifetime` (7 days by default). A disk added to `StorageOptions` later, built with `new LocalDisk(...)` or a custom driver, or rebuilt from replaced options, throws `NotSupportedException` from `TemporaryUrl` unless you give it `BuildTemporaryUrlsUsing`. Changing `ServeRoutePrefix` after startup has no effect. The URL starts with the root given to `AddSignedUrls` (your `APP_URL`), which must be an origin without a path, such as `https://example.com`. Signed responses are sandboxed with a CSP, `no-store` and `nosniff`. HTML, SVG and script files download instead of rendering. S3 presigned URLs last 1 second to 7 days. Upload URLs return the headers the client must send, and the signature binds them.

S3 objects are private unless a bucket policy makes them public. Canned ACLs are sent only when `UseAcls = true`, because buckets with "bucket owner enforced" reject them.

Return files from controllers with `ResponseAsync`, `DownloadAsync` or `ServeAsync`. All three stream and support:

- a single byte `Range` on GET, where several ranges get the full 200;
- `If-Range`, `416 Range Not Satisfiable`, `ETag`, `Last-Modified` and `304 Not Modified`;
- Laravel's `Content-Disposition` encoding.

Local ETags are weak.

## Uploads and form requests

`IFormFile`, `ValidationFile`, `IFormFileCollection`, and arrays/lists of `IFormFile` or `ValidationFile` can be members of an `IFormRequest` and validated with M15's file and wildcard rules. Field names are read as PHP reads them, and are case-sensitive. A collection member `photos` binds `photos[]` and `photos[key]` parts in PHP's array order, and `photos.*` errors use the same keys (`photos.0`, `photos.a`). A repeated plain `photos` keeps the last file, as PHP does. A deeper name such as `photos[][x]`, or a malformed one such as `photos[a]x`, is a 422 that names the part, where PHP would drop it silently. An `IFormFileCollection` member keeps each part's raw name (`photos[]`), so index or enumerate it rather than calling `GetFile("photos")`. See D18 in the parity notes.

```csharp
public sealed record UploadCoverRequest(ValidationFile Cover) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["cover"] = "required|file|mimes:png,jpg,gif,webp|max:5120",
    };
}

[Post("/posts/{post}/cover")]
public async Task<Response> Store([CurrentUser] AuthenticatedAuthor author, [FromBody] UploadCoverRequest payload, EditablePost post, IStorageManager storage, CancellationToken ct)
{
    if (post.AuthorId != author.Id)
        return Response.Error("Only the post's author can change its cover.", 403);
    // The extension comes from the content, never from the client's file name.
    var extension = payload.Cover.GuessExtension();
    if (extension is not ("png" or "jpg" or "gif" or "webp"))
        return Response.Error("The cover must be a PNG, JPEG, GIF or WebP image.", 422);
    var name = $"{post.Slug}.{extension}";
    var path = await payload.Cover.StorePubliclyAsAsync(storage, "covers", name, disk: "public", ct: ct);
    return Response.Text(storage.Disk("public").Url(path!), 201);
}
```

`HashName()` and `StoreAsync` use 40 random characters plus the extension guessed from the content (`.bin` for unknown bytes), cached per file as in Laravel. Unsupported file collection types (such as dictionaries or sets of files) report LN300. See the Publishing sample's `PostCoverController` for the full version, which also removes the stale variant when a cover changes format.

## Mail attachments and `storage:link`

Attach stored files to mailables with `Attachment.FromStorage(path)`, `Attachment.FromStorageDisk(disk, path)`, `AttachFromStorage` or `AttachFromStorageDisk`. A queued mail carries the disk and path, and the worker reads the file through the disk when it sends. The bytes are buffered into the message, so link to large files instead.

Create or remove the configured symbolic links with `StorageLinkCommand.Run(options, relative, force)` or `StorageLinkCommand.TryRunCli(args, options)` (`storage:link` / `storage:unlink`). The command refuses a link in any ancestor of the target. `AddStorage` tells the static file handler to follow each configured link, such as `public/storage`, and no other. The handler binds each link to its configured target when first used: if the link is later removed or re-pointed, requests under it get 404 until the application restarts. `Run` keeps an existing link, but reports one that does not reach the configured directory (compared by device and inode, so alias paths agree) or a directory or file standing in its place (`StorageLinkResult.TargetMismatch`, `NotALink`). Repoint a link with `storage:link --force` (`force: true`), remove a directory by hand, and restart.

Keys are limited to 1,024 UTF-8 bytes, with segments of at most 255 bytes; a longer key throws `StorageKeyTooLongException` (or returns false or null when the disk does not throw), and `Exists` answers false. Rewriting an existing file with `Put`, `Append` or `Prepend` keeps its visibility unless the call or the disk's configuration gives one. Disks whose locations (root, then prefixes) differ only in letter case are refused when the application is configured.

## Testing

In `LaraNet.Testing.Fakes`, replace any disk with an isolated temporary root:

```csharp
using var fake = LaraNet.Testing.Fakes.Storage.Fake(app, "public");
var image = UploadedFileFake.Image("cover.png", 640, 480).ToTestFile("cover");

(await app.PostMultipartAsync("/posts/hello/cover", [], [image])).AssertStatus(201);

fake.AssertExists("covers/hello.png");
fake.AssertCount("covers", 1);
```

`Storage.PersistentFake` keeps files across calls until cleaned up. A fake owns its root, under the test output directory, so a `configure` callback may not move it. It keeps the disk's `Throw` setting and builds temporary and upload URLs without a route. `UploadedFileFake.Image` writes PNG, JPEG, GIF, BMP, WebP or WBMP from the extension. `UploadedFileFake.Create` reports a size without allocating it.
