# Resource controllers, API resources and streaming responses

Start with [controller registration](routing.md). The same generated registry maps ordinary actions, resource controllers and single-action controllers. Import `LaraNet.Core.Routing`, `LaraNet.Core.Http` and `LaraNet.Core.Http.Resources`.

## Match a request

```csharp
router.Pattern("tenant", "[a-z0-9-]+");
router.Get("/archive/{year?}/{month?}", (_, request) =>
    ValueTask.FromResult(Response.Text(request.RouteParam("year") ?? "all")))
    .WhereNumber("year", "month");
router.Redirect("/old/{id}", "/articles/{id}");
router.PermanentRedirect("/news", "/articles");
router.View("/welcome", request => Response.Html("<h1>Welcome</h1>"));
router.Fallback((_, _) => ValueTask.FromResult(Response.NotFound()));
```

Optional segments go last. For a generated action, use a nullable scalar or supply an argument default, for example `[Get("/page/{page:int?}")]` with `Page(int? page)`. Use `WhereAlpha`, `WhereAlphaNumeric`, `WhereUuid`, `WhereUlid`, `WhereIn("kind", "post", "page")` or `Where("slug", "[a-z-]+")` on an imperative route. Register global patterns before mapping. Use .NET regular expressions without delimiters. A terminal parameter can span segments, for example `Where("path", ".*")` on `/docs/{path}`. Patterns the linear-time engine accepts run in time proportional to the input. Lookarounds and backreferences need the backtracking engine, bounded by `RouteParameterConstraint.BacktrackingTimeout` (1 ms per evaluation by default; set it before mapping routes). A timeout counts as a miss, as PCRE's backtrack limit does in PHP, so a catastrophic pattern answers 404 or 405 instead of tying up the server. Registering the same method and URI again replaces the earlier route, whatever constraints either carries, as Laravel does; `{id:int}` and `{post:slug}` count as `{id}` and `{post}` for this.

GET serves HEAD with no body. A method mismatch on a known path returns 405 and an Allow header. Automatic OPTIONS returns 200 with Allow unless the router has an explicit Options handler. On a route miss the kernel tries static files and the Vite proxy before a GET or HEAD fallback, then checks for a method mismatch. A fallback exposes the path as `fallbackPlaceholder`. A 405 uses the configured HTML error page for web requests and a JSON message for API requests. Use `router.Prefix("/admin").Name("admin.").Group(...)` to scope a fallback or prefix route names.

## Generate a resource table

```csharp
[ApiResource("photos", Only = ["index", "show"], Names = ["show=photos.detail"])]
public sealed class PhotosController
{
    public Response Index() => Response.NoContent();
    public Response Show(string photo, Request request)
        => new PhotoResource(photo).ToResponse(request);
}

public sealed class PhotoResource(string id) : JsonResource<string>(id)
{
    protected override ResourceObject ToArray(Request request) =>
        new ResourceObject().Add("id", Model)
            .When("cover", Model == "first", () => "/images/cover.jpg");
}
```

GET `/photos/first` now returns `{"data":{"id":"first","cover":"/images/cover.jpg"}}`. URL generation uses `photos.detail` with parameter `photo`.

| Action | Resource | ApiResource | Singleton |
|---|---|---|---|
| Index | GET /photos | GET /photos | — |
| Create | GET /photos/create | — | GET /profile/create if Creatable |
| Store | POST /photos | POST /photos | POST /profile if Creatable |
| Show | GET /photos/{photo} | GET /photos/{photo} | GET /profile |
| Edit | GET /photos/{photo}/edit | — | GET /profile/edit |
| Update | PUT or PATCH /photos/{photo} | PUT or PATCH /photos/{photo} | PUT or PATCH /profile |
| Destroy | DELETE /photos/{photo} | DELETE /photos/{photo} | DELETE /profile if Creatable or Destroyable |

Use `[Singleton("profile")]` or `[ApiSingleton("profile", Creatable = true)]` for one object. ApiSingleton drops the form pages. Use `Only` or `Except` to trim a table. `[Resources("photos", "images")]` and `[ApiResources(...)]` map the same controller at several paths. Member actions share the first path’s parameter name by default. Use `Parameters = ["photos=item", "images=item"]` for a shared parameter name. Put each controller's attribute on its own class when controllers differ.

`[Resource("photos.comments", Shallow = true)]` leaves collection routes under `/photos/{photo}/comments` and puts member routes at `/comments/{comment}`. The generator uses Doctrine’s English singularization rules. Use Parameters to override the result. It accepts Async suffixes. LN320 identifies a missing action. LN321 identifies a collision in the generated table. LN322 reports an invalid Missing callback. Use an accessible static method taking a Request and returning Response. Use `[ExplicitRoutes]` only when mapping the generated dispatchers yourself.

For a single action put `[Invoke("/status")]` on a class with `public Response Invoke()`. Put `[Middleware<Authenticate>(Except = ["index"])]` on a controller or use `Only = ["update", "destroy"]`. The generator registers the middleware and includes it in the selected dispatchers.

## Bind and authorize models

A C# enum parameter binds by case-insensitive member name or canonical defined integer value. Prefixes like + and redundant leading zeros are rejected. An unknown value answers 404. Model binding uses [registered binders](routing.md#route-model-binding). Custom field suffixes require generated model binding metadata. For `{post:slug}`, register `services.AddKeyedRouteModelBinder<Post, string, PostsBySlug>()`. Its BindAsync receives the key, field and cancellation token. Map supported fields explicitly to EF queries.

```csharp
[Resource("authors.posts", Only = ["show"], Scoped = true,
    Parameters = ["posts=post:slug"], Missing = nameof(Missing))]
public sealed class AuthorPosts
{
    public Response Show(Author author, Post post) => Response.Text(post.Title);
    public static Response Missing(Request request) => Response.Redirect("/authors");
}
```

Register the ordinary author binder and `services.AddScopedRouteModelBinder<Author, Post, string, AuthorPostsBinder>()`. Bind parent models before children in the method signature. The scoped binder must include the parent's key in the query, for example `db.Posts.SingleOrDefaultAsync(p => p.AuthorId == author.Id && p.Slug == key, ct)`. A custom key on a nested parameter also enables scoping. For automatic scoping, an imperative mapping can opt in with `ScopeBindings()` or opt out with `WithoutScopedBindings()`. A resource declaring `Scoped = true` always requires its parent, even on an explicit mapping. Use `Missing(request => ...)` to replace the 404. Ordinary and keyed binders implementing `ITrashedRouteModelBinder` receive the WithTrashed request. For EF Core models, `services.AddEfRouteModelBinder<AppDb, Post, int>()` (M23) binds through the context's query filters and lifts only the soft-delete filter on a WithTrashed route; see [database conveniences](database-conveniences.md#soft-deletes).

For imperative routes use `router.Get("/posts/{post}", handler).Can<User, Post>("read", "post")` or `router.Prefix("/admin").Can<User, Post>("edit", "post").Group(...)`. Authenticate before the policy middleware. For nested models use a generated dispatcher. Fluent Can and `[Can<User>("read", "post")]` both authorize the resolved child. A child outside the parent scope returns 404 before authorization. A handwritten handler lacks generated parent binding and cannot use a scoped child policy.

## Choose fields and metadata

Use `WhenLoaded("author", loaded, () => ...)` with EF's navigation load flag, `WhenCounted("comments_count", count)` with a nullable count, and `WhenNotNull("nickname", nickname)`. Use `MergeWhen(isAdmin, () => new ResourceObject().Add("level", 99))` for a group of fields. Supplying a delegate avoids evaluating a hidden value. Compose nested objects and arrays directly or with detached `ToJson()` snapshots.

```csharp
var tags = new ResourceArray().Add("public").When(isAdmin, () => "staff");
var details = new ResourceObject().Add("tags", tags)
    .When("editor", isAdmin, () => "staff");
return new ResourceObject().Add("details", details);
```

Omitted fields and list entries disappear at insertion time. Explicit JSON nulls remain. Lists have contiguous indices. `ToResponse` runs `ToArray`, `With` and the lazy values at once, so an exception reaches the error handler as usual. The response then writes the fields straight to `Utf8JsonWriter`, with no `JsonNode` tree and no reflection. A `JsonNode` value is copied when you add it. A nested `ResourceObject` or `ResourceArray` is kept as it is, so finish it before returning the response. `Resolve(request)`, `ToJson()` and `Response.JsonPayload` give detached `JsonNode` copies. Override `ToArray` on a resource and `With` on a collection: `Resolve` is sealed on both. To shape a list another way, derive from `JsonResource` and override `Resolve`.

```csharp
var collection = new ResourceCollection(ids.Select(id => new PhotoResource(id)));
return collection.Additional(new System.Text.Json.Nodes.JsonObject
{
    ["meta"] = new System.Text.Json.Nodes.JsonObject { ["total"] = ids.Count }
}).ToResponse(request);
```

Override `With(Request)` on a collection or individual resource to add top-level fields. Override `WithResponse` to change headers or status. `Wrap("photos")` and `WithoutWrapping()` affect that instance. Metadata requires an outer object and restores the data key. Collection items do not emit their own wrappers or top-level metadata.

## Send files and events

```csharp
return Response.Download(trustedPath, "résumé.pdf", contentType: "application/pdf");
```

Use a trusted server path. For user-controlled disk paths use [storage](storage.md) and its containment checks. Download infers the MIME type from the extension, falling back to `application/octet-stream`. It supports conditional requests, a single byte range and inline or attachment disposition. For generated content use `Response.StreamDownload(write, "report.csv")` or `Response.Stream(write, contentType: "text/csv")`. The callback receives the output stream and cancellation token. Leave the stream open. Headers must be final before the first write.

`Response.EventStream(events)` accepts an async sequence of `new StreamedEvent(data, "update")`, flushes each event and ends with an update containing `</stream>`. Laravel writes multiline strings verbatim. LaraNet prefixes each line with `data: ` after CR, LF or CRLF to keep the payload in one event. Unicode line separators stay in the data. The framework reserves the event stream content type, cache policy and buffering headers. Pass `endStreamWith: null` to omit the terminator. Use `Response.NoContent()` for an empty 204. For PHP-style JSON escaping pass a JsonNode and explicit flags, for example `Response.Json(node, JsonEncodingOptions.UnescapedUnicode | JsonEncodingOptions.UnescapedSlashes)`.

See the [tested parity and differences](../parity/routing.md).
