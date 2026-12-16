using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using Publishing.App.App.Models;
using Publishing.App.App.Http.Requests;
using Publishing.Data;

namespace Publishing.App.App.Http.Controllers;

public sealed class PostController
{
    private static readonly ErrorResponse DuplicateSlugError = new("Post slug already exists.");

    /// <summary>
    /// Compile-time Route Model Binding:
    /// /api/v1/posts/{post} resolves Post via IRouteModelBinder&lt;Post, string&gt; and auto-returns 404 when missing.
    /// </summary>
    [Get("/api/v1/posts/{post}")]
    public Response Show(Post post)
        => Response.Json(post, AppJsonContext.Default.Post);

    /// <summary>
    /// Creates a draft post via IPostStore. Returns 201 Created on success or 409 Conflict on duplicate slug.
    /// </summary>
    [Post("/api/v1/posts")]
    public async Task<Response> Store([FromBody] CreateDraftRequest payload, IPostStore posts, CancellationToken ct)
    {
        var result = await posts.CreateDraftAsync(payload, ct).ConfigureAwait(false);
        return result.IsConflict
            ? Response.Json(DuplicateSlugError, AppJsonContext.Default.ErrorResponse, statusCode: 409)
            : Response.Json(result.Post!, AppJsonContext.Default.Post, statusCode: 201);
    }
}
