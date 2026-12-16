## blade: misspelt model member (Views/pages/posts/index.blade.html: `{{ post.Title }}` -> `{{ post.Titel }}`)

Build: failed.

    <copy>/src/PoC.App/Views/pages/posts/index.blade.html(9,13): error LN104: 'PublishedPostRow' does not contain a definition for 'Titel' and no accessible extension method 'Titel' accepting a first argument of type 'PublishedPostRow' could be found (are you missing a using directive or an assembly reference?)

## razor: misspelt model member (Pages/Posts/Index.cshtml: `@post.Title` -> `@post.Titel`)

Build: failed.

    <copy>/benchmarks/RazorPages.Baseline/Pages/Posts/Index.cshtml(10,11): error CS1061: 'PublishedPostRow' does not contain a definition for 'Titel' and no accessible extension method 'Titel' accepting a first argument of type 'PublishedPostRow' could be found (are you missing a using directive or an assembly reference?)

## blade: misspelt component name (Views/pages/home.blade.html: `<p><a href=` -> `<x-feild name="note" label="Note" />`)

Build: failed.

    <copy>/src/PoC.App/Views/pages/home.blade.html(5,2): error LN103: Unknown component <x-feild>. Components are templates under Views/components/; this one would be components/feild.blade.html

## razor: misspelt partial name (Pages/Index.cshtml: `<p><a href=` -> `@await Html.PartialAsync("_Feild", new FieldModel("note", "Note"))`)

Build: passed.


Run: GET / -> 500.

## blade: misspelt route name (Views/pages/home.blade.html: `route("uploads.create")` -> `route("uploads.creat")`)

Build: failed.

    <copy>/src/PoC.App/Views/pages/home.blade.html(5,22): error LN110: No route is named 'uploads.creat'. Name it with .Name("uploads.creat") where the route is mapped. Named routes: home, login, login.store, logout, posts.create, posts.edit, posts.index, posts.publish, posts.store, posts.update, uploads.create, uploads.store

## razor: misspelt page name (Pages/Index.cshtml: `Url.Page("/Uploads")` -> `Url.Page("/Upload")`)

Build: passed.


Run: GET / -> 200.
    <p><a>Upload a file</a></p>
