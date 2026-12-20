# M27 · Starter kit, getting-started guide, and usability test kit

- **Date and revision:** 2026-12-19 (based on `main` at `14cc4e2`)
- **Status:** implemented and reviewed, usability test pending; no benchmarks (its plan has no benchmark item: a starter kit template is judged by the usability test, and its underlying runtime features are measured in M11, M17 and M22–M26)

## Decisions

1. **Target commit:** Mirrored `laravel/vue-starter-kit@b634812983c8757cfc75a3b22b60abc7fa69896d` (final Laravel 12 commit), adapted to Inertia v3 (`@inertiajs/vue3 3.11.0`) and Vite 8 (`vite 8.4.3`), matching `samples/Publishing`.
2. **Database default:** SQLite by default (`--database sqlite`), PostgreSQL optional (`--database postgres`). Added zero-dependency ADO.NET SQLite support in `LaraNet.Core` (`SqliteTokenRepository`, `SqliteQueue`, `SqliteFailedJobProvider`), `LaraNet.Data` (`SqliteSessionStore`), and `LaraNet.Testing` (`SqliteRefreshDatabase`).
3. **Two-factor authentication built (not deferred):** Added `src/LaraNet.Core/Auth/TwoFactor/` — RFC 6238 TOTP (160-bit secrets for security, HMAC-SHA1, constant-time window check), pure-C# QR Code SVG encoder (versions 1–10, EC Level M, independently verified with `rsvg-convert` + `zbarimg`), cache-backed replay protection, encrypted secrets and recovery codes at rest via `Encrypter`, single-use constant-time recovery codes, and `LaraNet.TwoFactor.AotProof`.
4. **Request-aware form requests & named error bags:** Added `IFormRequest.Rules(Request)` so `ProfileUpdateRequest` can ignore the current user's email without controller workarounds, and added optional `bag` parameter to `Redirect.WithErrors` and `Session.FlashErrors`.
5. **No `new` command in M22 Artisan:** Like Laravel (where `laravel/installer` is separate from `php artisan`), `dotnet new laranet-vue -n MyApp` is the idiomatic entry point; no `new` command was added to the in-app console.
6. **Zero CDN & security defaults:** Stripped `fonts.bunny.net` and `rsms.me` in favor of a local/system font stack; pinned `package-lock.json`; upgraded `@tailwindcss/vite` / `tailwindcss` to `4.2.2` to resolve Vite 8 peer conflict; `APP_KEY` never shipped; production boot fails clearly when `APP_KEY` is missing; password reset timebox set to 500 ms per `docs/parity/auth.md`.
7. **Native AOT boundary:** Framework and 2FA primitives are 100% Native AOT-clean (`LaraNet.TwoFactor.AotProof` published with zero warnings and passed). The generated starter kit uses EF Core runtime model building and `MigrateAsync()`, so it runs on JIT/self-contained deployment by default.
8. **Isolated template verification:** Added `scripts/dev/test-template.sh`, which packs all 6 packages into a `mktemp -d` feed with its own `NUGET_PACKAGES` and never clears `~/.nuget/packages`.
9. **Full frontend & Pest test parity:** Ported all 8 layouts, 23 application components, 21 shadcn-vue/reka-ui primitive directories, 4 composables, 11 typed route/action modules, and all 11 kit test files (39 kit tests + 9 LaraNet security/throttle/status tests = 48 total, passing on both SQLite and PostgreSQL).
10. **Browser E2E fixes caught during real runs:** Set `build.manifest: '.vite/manifest.json'` in `vite.config.ts` and registered `services.AddStaticFiles(publicDirectory)` in `AppServiceProvider.cs`; treated `MAIL_USERNAME=null` / `MAIL_PASSWORD=null` as unset and added opt-in `MAIL_AUTO_TLS` for local Mailpit testing (keeping `AutoTls = true` by default); fixed `User` to implement `IMailRecipient` and the 2-arg `INotifiable.RouteNotificationFor(string, Notification)` (otherwise `MailChannel` silently dropped verification/reset emails); added `FlexibleBoolJsonConverter` on `LoginRequest.Remember` for Reka UI checkbox strings sent via Inertia JSON; switched controller status redirects from `.InertiaFlash(request, "status", ...)` to `.With(request, "status", ...)` so session-backed `Status` props render properly (all 4 Playwright specs green against Mailpit).

## Next step

The owner runs the usability test using `docs/usability/` and updates `docs/usability/friction-list.md` with real-participant findings before closing the open ROADMAP box.
