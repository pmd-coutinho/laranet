# Server-rendered views

## Server-rendered views

Templates in `Views/**/*.blade.html` use Blade's syntax with C# expressions. The generator in LaraNet.Core compiles each one to a class, so a typo in a view fails the build with a diagnostic at the template's line (`LN100`–`LN114`), including an unknown model member, component, route name or translation key. `{{ }}` encodes by default, and the generator refuses output it cannot make safe, such as `{{ }}` in an unquoted attribute value. Views use no reflection and work with Native AOT.

An application project references the package (or, inside this repository, imports `buildTransitive/LaraNet.Core.targets`, as `samples/Publishing/Publishing.App/Publishing.App.csproj` does). Each file becomes a class named after its path: `Views/posts/index.blade.html` is `Views_Posts_Index` in the project's root namespace.

```blade
{{-- Views/layouts/app.blade.html --}}
<!DOCTYPE html>
<html lang="en">
<head><title>@yield('title')</title>@vite('resources/js/app.js')</head>
<body>
<nav>
@auth
    <span>{{ user<Author>()!.Name }}</span>
    <form method="post" action="{{ route("logout") }}">@csrf<button>Sign out</button></form>
@else
    <a href="{{ route("login") }}">Sign in</a>
@endauth
</nav>
@if (session("status") is { } status)<p role="status">{{ status }}</p>@endif
@yield('content')
</body>
</html>
```

```blade
{{-- Views/posts/create.blade.html --}}
@model(NewPostPage)
@extends('layouts.app')
@section('title', "New post")
@section('content')
<form method="post" action="{{ route("posts.store") }}">
    @csrf
    <x-field name="title" label="Title" />
    @error('title')<p class="error">{{ message }}</p>@enderror
    <button type="submit">Create</button>
</form>
@endsection
```

```csharp
// On a web route (router.Web()): render with the request, like Laravel's view().
[Get("/posts/create")]
public Response Create(Request request) => Views_Posts_Create.Render(request, new NewPostPage());
```

`Render(request, model)` (or `request.View(template)`) renders the page inside the route's middleware and returns it as an HTML response. That is what gives `@csrf`, `@error`, `old()`, `session()`, `route()`, `@auth`, `@can` and `@vite` the request's session, user, routes and assets, and it turns an exception in a template into the web group's 500 page. `Render(model)` without a request is for pages that need none of these: a view that uses one, itself or through its layout, partials or components, has it marked obsolete-as-error, and tests render it with `ViewRenderer.RenderToString`. `@can` needs `services.AddViewUser<TUser>()` with your session user type; `@vite` needs `services.AddVite(...)`. To render the HTML error pages (403, 404, 419, 500, ...) with a view, register an `IHtmlErrorPages` that calls your error view with `ErrorPage.For(status, message)`.

Under `dotnet watch`, a template edit appears in the running app in under half a second, without a restart.

The [dialect specification](../guide/blade-dialect.md) lists every directive, the component rules, where output may go, the build errors and the Blade features left out. The publishing app's views in `samples/Publishing/Publishing.App/Views/` are a complete example: a layout, components for form fields and the flash message, forms with validation errors and old input, and the error pages.
