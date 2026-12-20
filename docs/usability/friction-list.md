# M27 Friction List

## Part 1: Timed Participant-Brief Walkthrough (`Team Announcements`)

Executed against a freshly generated `laranet-vue` app (`WalkthroughApp`, SQLite, migrated and running) following `docs/usability/participant-brief-laranet.md` and using only `docs/guide/`.

- **Total elapsed time:** 3 min 28 sec (208 s) to green `vue-tsc` + `vite build` + 3/3 `AnnouncementsTest` feature tests passing.
  - Step 1 (Model + `AppDbContext` + migration + `migrate`): 45 s
  - Steps 2–5 (Policy, queued `Mailable`, `IFormRequest`, `AnnouncementController`, Inertia page + Vue page + sidebar link, 3 feature tests, debugging test 500s): 163 s

| ID | Step | Category | Description | Severity | Status | Owner |
|---|---|---|---|---|---|---|
| W1 | S5 | Template / Testing | `StarterKitTestApp` in `tests/*/TestCase.cs` duplicated service registration instead of sharing app registrations with `AppServiceProvider`, causing every new feature test to fail with `500 Server Error` until policies and controllers were registered twice. | High | Fixed in M27 round 1 (added `AppServiceProvider.RegisterAppServices(services)` invoked by both `AppServiceProvider.Register` and `TestCase.cs`) | M27 implementer |
| W2 | S1 | Tooling / Docs | `dotnet ef migrations add` fails if the `dotnet-ef` global tool is not installed; `docs/guide/` did not mention `dotnet tool install --global dotnet-ef` or the manual migration alternative. | High | Fixed in M27 round 1 (documented `dotnet tool install --global dotnet-ef` and manual `Migration` subclassing in `docs/guide/starter-kit.md`) | M27 implementer |
| W3 | S3 | Docs / Validation | `IFormRequest` lives in `LaraNet.Core.Http` (not `LaraNet.Core.Validation`), returns `RuleSet` (not `IReadOnlyDictionary<string, RuleSet>`), and validates via `LocalizedValidation.Run(input, request)`; `Envelope` and `Content` use init properties (`new() { Subject = ... }`), not constructor parameters. | Medium | Fixed in M27 round 1 (corrected and compile-verified all snippets in `docs/guide/starter-kit.md`) | M27 implementer |
| W4 | S2 | Console / Linux | `dotnet run -- make:policy AnnouncementPolicy` writes to capitalized `App/Policies/` instead of lowercase `app/Policies/`, creating a duplicate directory on case-sensitive Linux filesystems. | Medium | Scheduled (M22 console generator path casing option) | Owner |
| W5 | S2 | Console / DX | `make:policy AnnouncementPolicy` without `--model` generates an empty class instead of scaffolding `IResourcePolicy<User, TResource>` with `Authorize(...)`. | Medium | Scheduled (M22 `make:policy` stub improvement) | Owner |
| W6 | S3 | Template / DX | Adding a new page or form request requires registering DTOs on `AppInertiaJsonContext` and form requests on `StarterKitRequestsJsonContext`, and adding routes does not auto-generate typed Wayfinder helpers in `resources/js/routes/`. | Low | Documented in `docs/guide/starter-kit.md`; optional route codegen scheduled for a later milestone | Later milestone |

## Part 2: Template-Build Issues (Separate from Walkthrough)

Issues found and resolved while building the `laranet-vue` template itself:

| ID | Category | Description | Severity | Status | Owner |
|---|---|---|---|---|---|
| B1 | Packaging | `scripts/dev/pack-local.sh` cleared `~/.nuget/packages/laranet.*`, risking concurrent builds. | High | Fixed (`scripts/dev/test-template.sh` packs to an isolated scratch feed and `NUGET_PACKAGES`) | M27 implementer |
| B2 | Tooling | `@tailwindcss/vite@4.1.11` had a peer conflict with `vite@8.4.3`, blocking `npm ci`. | High | Fixed (bumped `tailwindcss` and `@tailwindcss/vite` to `4.2.2`) | M27 implementer |
| B3 | Framework / Validation | `IFormRequest.Rules()` originally accepted no `Request` parameter, forcing `ProfileUpdateRequest` uniqueness-ignore rules into controllers. | Medium | Fixed (added `IFormRequest.Rules(Request)`) | M27 implementer |
| B4 | Framework / Sessions | Named error bags (`confirmTwoFactorAuthentication`) could not be flashed cleanly via `Redirect.WithErrors(...)`. | Medium | Fixed (added optional `bag` parameter to `Redirect.WithErrors` and `Session.FlashErrors`) | M27 implementer |
| B5 | Console | `laranet new` interactive global tool is not shipped; onboarding uses `dotnet new laranet-vue -n MyApp`. | Low | Scheduled (revisit only if usability participants ask for interactive prompts) | Owner |
