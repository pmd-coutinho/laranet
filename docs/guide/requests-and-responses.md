# Requests and responses

## Requests

```csharp
request.Query("limit");         // the query-string value (repeated values joined with commas), or null
request.QueryValues("tag");     // every value of a repeated key, as StringValues
request.Header("Authorization"); // header value, or null
request.RouteParam("id");       // raw route value, or null
request.Path; request.Method; request.Aborted;
```

## Responses

```csharp
using LaraNet.Core.Http;

Response.Text("OK");
Response.Json(issue, AppJsonContext.Default.Issue);                 // source-generated JSON (recommended)
Response.Json(issue, AppJsonContext.Default.Issue, statusCode: 201)
        .WithHeader("Location", $"/issues/{issue.Id}");
Response.Error("Issue not found.", 404);                           // {"error":"Issue not found."}
Response.ValidationFailed(errors);                                 // 422 {"errors":{"field":["message"]}}
Response.Json(anything);                                           // reflection-based System.Text.Json fallback
Response.Empty(204);
Response.NotFound(); Response.Unauthorized(); Response.Forbidden(); // plain-text bodies
```

`Response.Error` and `Response.ValidationFailed` produce the same JSON shapes as the framework's own 400, 415, 422 and 500 responses, so an API's errors look alike without an error class of your own.

`WithHeader` and `WithStatus` mutate the response in place. A response kept in a `static readonly` field and returned to many requests must be frozen first with `.Freeze()`. Calling `WithHeader` on a frozen response returns a copy.

### JSON metadata

Declare a `JsonSerializerContext` in your project for your request and response types (the template creates `AppJsonContext`):

```csharp
using System.Text.Json.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Issue))]
[JsonSerializable(typeof(CreateIssueRequest))]
public sealed partial class AppJsonContext : JsonSerializerContext;
```

The LaraNet generator looks for `[JsonSerializable]` entries on contexts **in the same project** as the controller. When it finds the body type, the dispatcher reads the body with that metadata. Otherwise it falls back to reflection-based deserialization with web defaults (camelCase, case-insensitive). A context in a referenced class library is not discovered. Types from a referenced library can be listed on a context in your project. Set `PropertyNameCaseInsensitive = true` as above to accept `{"Title": ...}` as well as `{"title": ...}`, like ASP.NET Core's web defaults; without it, property names in request bodies must match the naming policy exactly.

## Request lifecycle

Route handlers, `IMiddleware.HandleAsync`, `NextMiddleware` and `IHttpKernel.HandleAsync` now return `ValueTask<Response>`. For synchronous route lambdas use `ValueTask.FromResult(response)`. Await each result once. Controller actions still support `Response`, `Task<Response>` and `ValueTask<Response>`.

Middleware should pass the current request to `next(request)`. Keep request-specific data on the request or in method locals. Use scoped middleware when it needs scoped constructor dependencies. Hosted requests and HTTP contexts can be reused after completion. Call `.Freeze()` on cached responses before sharing them across requests.

The host passes the output response to the kernel so it can write while the DI scope is alive. Omitting the output is intended for standalone kernel calls that inspect the result after the scope closes.
