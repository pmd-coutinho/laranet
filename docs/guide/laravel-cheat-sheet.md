# Laravel to LaraNet cheat sheet

## CLI / Artisan

| Laravel | LaraNet |
|---|---|
| `laravel new my-app` | `dotnet new laranet-vue -n MyApp` |
| `php artisan key:generate` | `dotnet run -- key:generate` |
| `php artisan migrate` | `dotnet run -- migrate` |
| `php artisan migrate:fresh` | `dotnet run -- migrate:fresh` |
| `php artisan migrate:status` | `dotnet run -- migrate:status` |
| `php artisan db:seed` | `dotnet run -- db:seed` |
| `php artisan route:list` | `dotnet run -- route:list` |
| `php artisan queue:work` | `dotnet run -- queue:work` |
| `php artisan schedule:run` | `dotnet run -- schedule:run` |
| `php artisan make:controller PostController` | `dotnet run -- make:controller PostController` |
| `php artisan make:request StorePostRequest` | `dotnet run -- make:request StorePostRequest` |
| `php artisan make:policy PostPolicy` | `dotnet run -- make:policy PostPolicy` |
| `php artisan make:mail PostPublishedMail` | `dotnet run -- make:mail PostPublishedMail` |
| `php artisan make:job ProcessPostJob` | `dotnet run -- make:job ProcessPostJob` |
| `php artisan make:migration CreatePostsTable` | `dotnet ef migrations add CreatePostsTable` |
| `php artisan test` | `dotnet test` |

## Folders

| Laravel | LaraNet (`laranet-vue`) |
|---|---|
| `app/Http/Controllers/` | `app/Http/Controllers/` |
| `app/Http/Requests/` | `app/Http/Requests/` |
| `app/Models/` | `app/Models/` |
| `app/Policies/` | `app/Policies/` |
| `app/Providers/` | `app/Providers/` |
| `config/*.php` | `config/*.json` + `.env` |
| `database/migrations/` | `database/Migrations/` |
| `database/factories/` | `database/Factories/` |
| `database/seeders/` | `database/Seeders/` |
| `resources/js/pages/` | `resources/js/pages/` |
| `resources/views/app.blade.php` | `resources/views/inertia/app.blade.html` |
| `public/build/` | `wwwroot/build/` |
| `routes/web.php`, `settings.php` | `routes/WebRoutes.cs`, `SettingsRoutes.cs`, `AuthRoutes.cs` |
| `tests/Feature/` | `tests/MyApp.Tests/Feature/` |

## Common APIs

| Laravel | LaraNet |
|---|---|
| `Auth::user()` | `request.GetUser<User>()` |
| `Auth::login($user, $remember)` | `await request.Auth().LoginAsync(user, remember)` |
| `Auth::logout()` | `await request.Auth().LogoutAsync()` |
| `Hash::make($pw)` / `Hash::check($pw, $h)` | `hasher.Make(pw)` / `hasher.Check(pw, h)` |
| `redirect()->route('dashboard')` | `Response.Redirect(urls.Route("dashboard"))` |
| `back()->withErrors([...])` | `Redirect.Back(request).WithErrors(request, new() { ... })` |
| `Inertia::render('Dashboard')` | `Inertia.Render(request, new DashboardPage())` |
| `Password::sendResetLink($creds)` | `await request.Passwords().SendResetLinkAsync(creds)` |
| `URL::temporarySignedRoute(...)` | `signer.TemporarySignedRoute(...)` |
| `Gate::authorize('delete', $post)` | `request.Gate().Authorize("delete", post)` |
| `$this->actingAs($user)->get('/dashboard')` | `await env.App.ActingAs(user).GetAsync("/dashboard")` |
| `$response->assertRedirect('/login')` | `res.AssertRedirect("/login")` |
| `$this->assertDatabaseHas('users', [...])` | `await env.Db.AssertDatabaseHas("users", ("email", "..."))` |
