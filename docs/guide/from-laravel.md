# Coming from Laravel

LaraNet keeps Laravel's everyday workflow while embracing .NET 10's type safety, dependency injection, and compile-time source generation.

## What maps 1:1

- **Routing:** `routes/WebRoutes.cs`, `AuthRoutes.cs`, `SettingsRoutes.cs` with groups, prefixes, named routes, and middleware (`auth`, `verified`, `signed`, `password.confirm`, `guest`, `throttle`).
- **Validation:** `IFormRequest` with Laravel rule strings (`"required|string|email|max:255|unique:users,email"`), `Rule.*` builders, `Rules(Request)` for user-aware rules, `Messages()`, `Attributes()`, and `WithValidator()`.
- **Inertia v3 & Vue 3:** `Inertia.Render(request, new DashboardPage())`, shared props, flash data, named error bags, and Vite 8.
- **Mail, Notifications, Queues, Events:** `Mailable`, `Notification` (`mail`, `database`, `broadcast`), `ShouldQueue` jobs, `queue:work`, and event listeners.
- **Authorization:** Gates and `IResourcePolicy<TUser, TResource>` sharing one authorization path with `[Can]`, `.Can(...)`, `@can`, and `form.Authorize(request)`.
- **Console (Artisan):** `dotnet run -- <command>` (`make:*`, `migrate`, `key:generate`, `route:list`, `queue:work`, `schedule:run`).
- **Testing:** `TestApplication`, `ActingAs`, `AssertRedirect`, `AssertSessionHasErrors`, `AssertDatabaseHas`, `RefreshDatabase`, `Mail.Fake`, `Queue.Fake`.

## What differs (and why)

### 1. EF Core instead of Eloquent
LaraNet intentionally uses **Entity Framework Core** rather than cloning Active Record:
- Query through `AppDbContext` (`DbSet<User>`, LINQ) instead of `User::where(...)`.
- Relationships require explicit `.Include(p => p.User)` (no surprise lazy-loading N+1 queries).
- Schema changes use `dotnet ef migrations add Name` and apply with `dotnet run -- migrate`.
- LaraNet adds Laravel conveniences on top: `Paginate`, `SimplePaginate`, `CursorPaginate`, soft deletes, automatic timestamps, `FindOrFail`, `DB.Transaction`, and `model:prune`.

### 2. Dependency injection instead of Facades
There are no global static facades for request-scoped state because LaraNet runs as a long-lived process serving concurrent requests:
- Inject services (`AppDbContext`, `IHasher`, `TwoFactorAuthenticationProvider`, `UrlGenerator`) or use per-request extensions (`request.Auth()`, `request.Passwords()`, `request.Session()`, `request.Gate()`).

### 3. Build-time checks & source generators
A Roslyn source generator compiles routes, Blade views, form requests, Inertia page models, and jobs into plain C# at build time. Typos in route parameters, view members, translation keys, or validation rule strings fail `dotnet build` (`LN*` diagnostics) instead of failing at runtime.

### 4. Native AOT
Framework packages (`LaraNet.Core`, `LaraNet.Data`, `LaraNet.Mail`, `LaraNet.Storage`, and two-factor authentication) are reflection-free and publish cleanly with Native AOT (verified by `scripts/dev/aot-proofs.sh`). The `laranet-vue` starter kit itself uses EF Core runtime model building and `Database.MigrateAsync()`, so it runs on standard JIT/self-contained deployment by default. Native AOT for an EF Core app requires an EF Core compiled model and externalized migrations.
