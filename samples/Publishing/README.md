# Publishing sample

The publishing sample is one application that grows with LaraNet: a JSON API under `/api/v1` that takes a post from draft to publication, browser pages in Blade under `/posts`, the same pages in Vue through Inertia under `/inertia`, a live page over websockets, accounts with password reset and email verification, and the notification an author gets when a post is published. It is the app the benchmarks, the browser suites and many integration tests run.

- `Publishing.App` is the application, laid out like a Laravel app: `App/Http/Controllers`, `App/Http/Requests`, `App/Policies`, `App/Jobs`, `App/Notifications`, `Routes/`, `Views/`, `lang/` and `resources/js`.
- `Publishing.Data` holds its EF Core model, migrations and seeder, and the JSON contracts it shares with the Minimal API baseline in `benchmarks/`.

The commands below run from the repository root.

## Run it

In-memory mode (default):
```bash
dotnet run --project samples/Publishing/Publishing.App -c Release -- --port 8080
```

PostgreSQL database mode (runs migration + repeatable seed with `--migrate`):
```bash
dotnet run --project samples/Publishing/Publishing.App -c Release -- --port 8080 \
  --connection-string "Host=127.0.0.1;Port=5432;Database=laranet_poc" \
  --db-max-pool-size 32 --migrate
```

With the services from `docker-compose.yml` (`docker compose up -d --wait`), use `--connection-string "Host=127.0.0.1;Port=55432;Database=laranet_poc;Username=postgres"`; `--migrate` creates the database.

Use `--enable-worker` with PostgreSQL to process notifications. Without it, publishing still saves the event and pending notification for a later worker. The sample receiver deduplicates by event ID in memory. A durable external receiver needs to keep those IDs across restarts.

Only draft edits require author authentication. Both hosts use a random process-local signing key unless you set `LARANET_AUTH_SIGNING_KEY`. To issue sample tokens in another process, pass the same configured key to `new AuthorTokenAuthenticator(key).CreateToken(authorId)` and send the result as a Bearer token. The benchmark supplies its own temporary key. Keep these sample hosts on a trusted network. Publishing and the notification inspection endpoints, including stored delivery error messages, are open.

Test endpoints:
```bash
curl -i http://localhost:8080/health
curl -i http://localhost:8080/api/v1/users/42
curl -i -X POST http://localhost:8080/api/v1/users \
  -H "Content-Type: application/json" \
  -H "X-Correlation-Id: demo-1" \
  -d '{"name":"Alice","email":"alice@laranet.dev","role":"admin"}'
curl -i http://localhost:8080/api/v1/posts/hello-laranet
curl -i -X POST http://localhost:8080/api/v1/posts \
  -H "Content-Type: application/json" \
  -d '{"slug":"my-draft","title":"My Draft","body":"Draft content"}'
```

## Web routes

The sample app also serves browser pages ([WebRoutes.cs](Publishing.App/Routes/WebRoutes.cs)): sign in at `/login`, an upload form at `/uploads`, and with PostgreSQL the draft pages at `/posts` (create, edit, publish). Sign in as any seeded author, for example `ada@laranet.dev`, with the demo password `password`. Only the web routes use sessions, cookies and CSRF; the JSON API under `/api/v1` and `/health` behave as before. See [Browser routes](../../docs/guide/browser.md#browser-routes) and the [M9 decision](../../docs/decisions/2026-12-14-m9-browser-foundations.md).

The posts page caches its list of published posts (M13) under a versioned key; publishing a post or editing a draft, on the pages or through the API, bumps the version after the commit, so no later page view serves the old list. `LARANET_CACHE_STORE` picks the store: `array` (default, per process), `file` (under `LARANET_CACHE_PATH`), `database` or `null`; `LARANET_SESSION_STORE=cache` keeps sessions in it. See [Cache](../../docs/guide/cache.md#cache) and the [M13 decision](../../docs/decisions/2026-12-15-m13-cache.md).

- Sessions live in PostgreSQL when a connection string is given (run `--migrate` once for the `laranet_sessions` table) and in the encrypted cookie otherwise. Choose with `--session-store cookie|database` or `LARANET_SESSION_STORE`.
- Cookie keys are in memory unless `LARANET_KEYS_DIRECTORY` names a directory, so sessions end when the process restarts.
- Static files come from `samples/Publishing/Publishing.App/public`.
- The pages are Blade-style views in [`samples/Publishing/Publishing.App/Views`](Publishing.App/Views): `layouts/app` (navigation, signed-in author, flash message), components `field`, `textarea` and `flash`, the pages under `pages/`, and `errors/error` for every HTML error page. Controllers return `Views_Pages_Posts_Index.Render(request, model)`. View models are in [`ViewModels.cs`](Publishing.App/App/Http/Views/ViewModels.cs). See [Server-rendered views](../../docs/guide/views.md#server-rendered-views) and the [dialect specification](../../docs/guide/blade-dialect.md). For a fast loop, run `dotnet watch --project samples/Publishing/Publishing.App` (Debug): template edits show without a restart.

### Vue pages through Inertia (M11)

The same pages also exist as Vue 3 pages through [Inertia](../../docs/guide/inertia.md#inertia), under `/inertia` (`/inertia/login`, `/inertia/uploads`, and with PostgreSQL `/inertia/posts`). They sit next to the Blade pages, which are unchanged. The Vue code is in [`samples/Publishing/Publishing.App/resources/js`](Publishing.App/resources/js), the controllers are in `App/Http/Controllers/Vue`, the page models are in `App/Http/InertiaPages`, and the root view is `Views/inertia/app.blade.html`. Build the front end before running the app (Node 22; on NixOS use `nix shell nixpkgs#nodejs_22`):

```bash
cd samples/Publishing/Publishing.App
npm ci
npm run build        # public/build (client) and bootstrap/ssr/app.js (SSR)
npm run typecheck    # vue-tsc against the generated resources/js/types/inertia.generated.d.ts
```

For server-side rendering, run `node bootstrap/ssr/app.js` (port 13714) and start the app with `LARANET_INERTIA_SSR=1`. A .NET build regenerates `resources/js/types/inertia.generated.d.ts` from the page models. `scripts/browser/run.sh m11` runs the Playwright suite in `tests/browser/m11` with and without SSR. The Laravel differential test is in [`conformance/`](../../conformance) (see the [M11 decision](../../docs/decisions/2026-12-15-m11-inertia.md)).

### Broadcasting and live props (M12)

The app runs a Reverb-compatible websocket server in its own process, on its own port. Echo in the Vue pages connects to it with the key `laranet-key` (`REVERB_APP_ID`, `REVERB_APP_KEY` and `REVERB_APP_SECRET` override the app; without a secret each process makes its own). `/inertia/live` lists the newest posts as an Inertia live prop: publishing a post sends the new list in the `PostPublished` event, so open pages change without a request. A signed-in author also sees their drafts there; saving a draft makes those pages reload them. The page shows who else is reading through the `posts.live` presence channel. The draft editor's `post` prop is live too: a save in another tab offers to load the saved version. The channel rules are in [`App/Broadcasting`](Publishing.App/App/Broadcasting/LiveBroadcasting.cs). Only the Inertia publish and save actions broadcast; the JSON API does not. `scripts/browser/run.sh m12` runs the two-browser Playwright suite in `tests/browser/m12`, and [`conformance/broadcast`](../../conformance/broadcast/README.md) holds the Reverb differential (see the [M12 decision](../../docs/decisions/2026-12-15-m12-broadcasting.md)).

## Validating draft requests

A typed `[FromBody]` parameter can implement `IFormRequest`. Its `Rules()` method declares Laravel validation rules (M15, see the [validation parity table](../../docs/parity/validation.md)), and a hand-written `Validate()` remains an escape hatch. In the [draft endpoint](Publishing.App/App/Http/Controllers/PostController.cs), the body comes first so the generated dispatcher validates it before resolving the controller and post store. The [draft rules](Publishing.App/App/Http/Requests/CreateDraftRequest.cs) give the same results as the hand-written checks in [`Publishing.Data`](Publishing.Data/Contracts.cs) that they replace, and `SampleRulesM15Tests` compares the two.

| Input to `POST /api/v1/posts` | HTTP response | Database behavior |
|---|---|---|
| Empty body, JSON null or malformed JSON | 400 with a generic `error` | No SQL |
| Nonempty body without a JSON media type | 415 with a generic `error` | No SQL |
| Body exceeds Kestrel's request size limit | 413 | No SQL |
| Invalid fields | 422 with an `errors` object keyed by field | No SQL |
| New draft | 201 with the post | One insert |
| Existing slug | 409 with a duplicate-slug `error` | Unique constraint rejects the insert |
| Unexpected action failure | 500 with a generic `error` and `X-Correlation-Id` | Use the ID to find the exception in server logs |

Use a nonblank title of at most 200 Unicode code points and a slug of at most 160 lowercase ASCII letters or digits separated by single hyphens. A string body is required and may be empty. Neither the title nor the body may contain a NUL character.

The generated dispatcher recognizes the common JSON and UTF-8 content types directly and delegates other values to ASP.NET Core. For typed form objects with generated JSON metadata, it can check for incomplete input before deserialization when Kestrel already has the complete body in one segment and the declared size is at most 4 KiB. Large, chunked and fragmented requests still use streaming deserialization. Kestrel’s request size limit still applies.
