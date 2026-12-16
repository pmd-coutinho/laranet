# Middleware

## Middleware

```csharp
using LaraNet.Core.Http;

public sealed class RequireApiKey : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (request.Header("X-Api-Key") is null)
            return Response.Error("API key required.", 401);
        var response = await next(request).ConfigureAwait(false);
        return response.WithHeader("X-Checked", "1");
    }
}
```

Attach middleware in one of three ways:

- `[Middleware<RequireApiKey>]` on a controller class or action. Class middleware runs first. `RegisterControllers` registers the type as scoped. The middleware is part of the generated dispatcher, so it runs however the route is mapped, including explicit `router.Put(...)` maps. It runs after any group or global middleware and before the body is read. Do not also add the same middleware to the route's group, or it runs twice.
- `router.Middleware<RequireApiKey>().Group(...)` or `router.Prefix("x").Middleware<T>()`. You must register `T` yourself; `Build()` reports it when you forget.
- Globally with `Application.Configure().WithMiddleware(m => m.Use<T>())` (scoped) or `m.UseSingleton<T>()`.

Middleware with no per-request fields can be registered as a singleton. Keep per-request data on the `Request` (`SetItem`/`GetItem`) or in locals. Requests and HTTP contexts are pooled and reused.
