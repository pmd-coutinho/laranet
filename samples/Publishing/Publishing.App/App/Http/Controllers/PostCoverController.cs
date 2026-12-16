using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Storage;
using Microsoft.AspNetCore.Http;
using Publishing.App.App.Models;
using Publishing.Data;

namespace Publishing.App.App.Http.Controllers;

public sealed record UploadPostCoverRequest(IFormFile Cover) : IFormRequest
{
    // mimes: checks the type guessed from the bytes, not the client's file name (Laravel's mimes rule).
    public RuleSet Rules() => new()
    {
        ["cover"] = "required|file|mimes:png,jpg,gif,webp|max:5120",
    };
}

public sealed record PostCoverResponse(string Slug, string Path, string Url);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PostCoverResponse))]
internal sealed partial class PostCoverJsonContext : JsonSerializerContext;

/// <summary>
/// M20: a post's cover image on the <c>public</c> disk (or an S3 disk configured as <c>public</c>). Only the post's
/// author may upload it. The file name is the post's slug plus the extension the image's bytes say it is, never the
/// client's name, and the variants with other extensions are removed so exactly one cover exists.
/// </summary>
public sealed class PostCoverController
{
    /// <summary>The cover formats and their extensions, as the mimes rule guesses them from content.</summary>
    internal static readonly string[] Extensions = ["png", "jpg", "gif", "webp"];

    private static readonly Response NotTheAuthor = Response.Json(
        new ErrorResponse("Only the post's author can change its cover."), AppJsonContext.Default.ErrorResponse, statusCode: 403).Freeze();

    // Order: authentication (group middleware), body (415/400/422), post (404), ownership (403), action.
    [Post("/api/v1/posts/{post}/cover")]
    public async Task<Response> Store(
        [CurrentUser] AuthenticatedAuthor author,
        [FromBody] UploadPostCoverRequest payload,
        EditablePost post,
        IStorageManager storage,
        CancellationToken ct)
    {
        if (post.AuthorId != author.Id)
            return NotTheAuthor;

        var extension = ValidationFile.FromFormFile(payload.Cover).GuessExtension();
        if (extension is null || Array.IndexOf(Extensions, extension) < 0)
            return Response.Error("The cover must be a PNG, JPEG, GIF or WebP image.", 422);

        var disk = storage.Disk("public");
        var storedPath = await disk.PutFileAsAsync("covers", payload.Cover, $"{post.Slug}.{extension}", ct: ct);
        if (storedPath is null)
            return Response.Error("Could not store cover image.", 500);

        foreach (var stale in Extensions)
        {
            if (stale != extension)
                await disk.DeleteAsync($"covers/{post.Slug}.{stale}", ct);
        }

        var url = disk.Url(storedPath);
        return Response.Json(new PostCoverResponse(post.Slug, storedPath, url), PostCoverJsonContext.Default.PostCoverResponse, statusCode: 201);
    }

    [Get("/api/v1/posts/{slug}/cover")]
    public async Task<Response> Show(string slug, IStorageManager storage, CancellationToken ct)
    {
        var disk = storage.Disk("public");
        foreach (var extension in Extensions)
        {
            var path = $"covers/{slug}.{extension}";
            if (await disk.FileExistsAsync(path, ct))
                return await disk.ResponseAsync(path, ct: ct);
        }
        return Response.Error("Cover image not found.", 404);
    }
}
