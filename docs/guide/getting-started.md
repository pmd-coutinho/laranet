# Getting started with LaraNet

LaraNet is a Laravel-inspired web framework for .NET 10. If you know Laravel, you can start a full-stack app with Inertia v3, Vue 3, Tailwind CSS v4, authentication, email verification, password reset, settings, and TOTP two-factor authentication in a couple of commands.

## Prerequisites

- **.NET 10 SDK** (`dotnet --version` should report `10.0.x`)
- **Node.js 22+** (`node --version` and `npm --version`)

## Create a new app (`laranet-vue`)

Install the template package and scaffold your application:

```sh
dotnet new install LaraNet.Templates
dotnet new laranet-vue -n MyApp
cd MyApp
```

By default, `laranet-vue` uses **SQLite** (`database/database.sqlite`), **file cache**, **database sessions**, **database queues**, and the **log mailer** — zero external services required.

To use **PostgreSQL** instead:

```sh
dotnet new laranet-vue -n MyApp --database postgres
```

To leave features out, as Laravel's Fortify `features` list does, pass `--noRegister` (no `/register` routes, controller, request, page or links) or `--noTwoFactor` (no two-factor routes, challenge page or setup UI; login never asks for a code). The code is removed from the generated app, not hidden, so the routes answer 404. Add the feature back later by copying it from a default app.

**Who creates the first user when registration is off?** LaraNet has no `tinker` and no `make:user` command, so use the seeder: `dotnet run -- db:seed` runs `database/Seeders/DatabaseSeeder.cs`, which creates Laravel's starter-kit Test User (`test@example.com`, password `password`; run it once, it does nothing when that user exists). For a real first account, edit the seeder to create your own user (name, email, a password you pass in from `env()` rather than a literal, `UserFactory.Create(..., hasher: ...)`) before you run it; in production `db:seed` needs `--force`. Delete the Test User afterwards. See [the starter kit guide](starter-kit.md#creating-the-first-user-with---noregister).

## First-run setup

```sh
cp .env.example .env
dotnet run -- key:generate
dotnet run -- migrate
npm ci
npm run build
```

Then start the backend server (default port `5000`):

```sh
dotnet run
```

In a second terminal, run Vite for hot reload during development:

```sh
npm run dev
```

Visit `http://localhost:5000`.

## Running the bundled tests

The generated solution includes `tests/MyApp.Tests/` written with LaraNet's M19 testing helpers and an isolated SQLite `RefreshDatabase`:

```sh
dotnet test
```

## Where to go next

- [Starter kit guide](starter-kit.md) — folder structure, auth & 2FA toggles, adding a new page.
- [Coming from Laravel](from-laravel.md) — what maps 1:1 and what differs (EF Core, DI, source generators, Native AOT).
- [Laravel to LaraNet cheat sheet](laravel-cheat-sheet.md) — commands, folders, helpers, config, and testing side by side.
- For an API-only project, use `dotnet new laranet-api -n MyApi`.
