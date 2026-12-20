# Starter kit parity with `laravel/vue-starter-kit`

Target commit: **`laravel/vue-starter-kit@b634812983c8757cfc75a3b22b60abc7fa69896d`** (final Laravel 12 commit, 2026-03-16), adapted for Inertia v3 and Vite 8.

## Pages (12)

| Laravel Page | LaraNet Implementation (`resources/js/pages/`) | Status |
|---|---|---|
| `Welcome.vue` | `Welcome.vue` | Done (no CDN fonts) |
| `Dashboard.vue` | `Dashboard.vue` | Done |
| `auth/Login.vue` | `auth/Login.vue` | Done |
| `auth/Register.vue` | `auth/Register.vue` | Done |
| `auth/ForgotPassword.vue` | `auth/ForgotPassword.vue` | Done |
| `auth/ResetPassword.vue` | `auth/ResetPassword.vue` | Done |
| `auth/VerifyEmail.vue` | `auth/VerifyEmail.vue` | Done |
| `auth/ConfirmPassword.vue` | `auth/ConfirmPassword.vue` | Done |
| `auth/TwoFactorChallenge.vue` | `auth/TwoFactorChallenge.vue` | Done |
| `settings/Profile.vue` | `settings/Profile.vue` | Done |
| `settings/Security.vue` | `settings/Security.vue` | Done (password + 2FA) |
| `settings/Appearance.vue` | `settings/Appearance.vue` | Done |

## Layouts (8), components (23), UI primitives (21), and typed routes (11)

- **Layouts (`resources/js/layouts/`):** `AppLayout.vue`, `AuthLayout.vue`, `app/AppSidebarLayout.vue`, `app/AppHeaderLayout.vue`, `auth/AuthSimpleLayout.vue`, `auth/AuthCardLayout.vue`, `auth/AuthSplitLayout.vue`, `settings/Layout.vue`.
- **Application components (`resources/js/components/*.vue`):** `AlertError`, `AppContent`, `AppHeader`, `AppLogo`, `AppLogoIcon`, `AppShell`, `AppSidebar`, `AppSidebarHeader`, `AppearanceTabs`, `Breadcrumbs`, `DeleteUser`, `Heading`, `InputError`, `NavFooter`, `NavMain`, `NavUser`, `PasswordInput`, `PlaceholderPattern`, `TextLink`, `TwoFactorRecoveryCodes`, `TwoFactorSetupModal`, `UserInfo`, `UserMenuContent`.
- **UI primitives (`resources/js/components/ui/`):** `alert`, `avatar`, `badge`, `breadcrumb`, `button`, `card`, `checkbox`, `collapsible`, `dialog`, `dropdown-menu`, `input`, `input-otp`, `label`, `navigation-menu`, `select`, `separator`, `sheet`, `sidebar`, `skeleton`, `spinner`, `tooltip` (MIT shadcn-vue / reka-ui).
- **Typed route & action modules (`resources/js/routes/`, `resources/js/actions/`):** `routes/{index,appearance,login,password,password/confirm,profile,register,security,two-factor,two-factor/login,verification}/index.ts` and `actions/App/Http/Controllers/Settings/{ProfileController,SecurityController}.ts`, backed by `resources/js/wayfinder/index.ts`.
- **Composables (`resources/js/composables/`):** ported from the target commit (`useAppearance` with cookie + `localStorage` persistence, etc.).

## Routes

All 29 routes are mapped in `routes/WebRoutes.cs`, `routes/AuthRoutes.cs`, and `routes/SettingsRoutes.cs`:
- App: `GET /up`, `GET /` (`home`), `GET /dashboard` (`dashboard`, `auth` + `verified`).
- Settings: `GET /settings`, `GET/PATCH /settings/profile` (`profile.edit`/`update`), `DELETE /settings/profile` (`profile.destroy`), `GET /settings/security` (`security.edit`, conditional `password.confirm` when `TwoFactorOptions.Enabled && TwoFactorOptions.ConfirmPassword`), `PUT /settings/password` (`user-password.update`, `throttle:6,1`), `GET /settings/appearance` (`appearance.edit`).
- Auth: `login`, `login.store`, `logout`, `register`, `register.store`, `password.request`, `password.email`, `password.reset`, `password.update`, `verification.notice`, `verification.verify` (`signed`, `throttle:6,1`), `verification.send` (`throttle:6,1`), `password.confirm`, `password.confirmation` (JSON `{ confirmed }`, honours `AuthOptions.PasswordTimeout` / `?seconds=`), `password.confirm.store`.
- Two-factor: `two-factor.login`, `two-factor.login.store` (throttled 5/min per login session), `two-factor.enable`, `two-factor.disable`, `two-factor.confirm`, `two-factor.qr-code`, `two-factor.secret-key`, `two-factor.recovery-codes`, `two-factor.regenerate-recovery-codes`.

## Generated-app feature tests (39 kit tests + 9 LaraNet tests = 48)

| Kit Pest file | LaraNet xUnit file (`tests/LaraNetVue.Tests/Feature/`) | Tests |
|---|---|---|
| `ExampleTest.php` | `ExampleTest.cs` | `Returns_A_Successful_Response` |
| `DashboardTest.php` | `DashboardTest.cs` | `Guests_Are_Redirected_To_The_Login_Page`, `Authenticated_Users_Can_Visit_The_Dashboard` |
| `Auth/AuthenticationTest.php` | `Auth/AuthenticationTest.cs` | `Login_Screen_Can_Be_Rendered`, `Users_Can_Authenticate_Using_The_Login_Screen`, `Users_With_Two_Factor_Enabled_Are_Redirected_To_Two_Factor_Challenge`, `Users_Can_Not_Authenticate_With_Invalid_Password`, `Users_Can_Logout`, `Users_Are_Rate_Limited` |
| `Auth/EmailVerificationTest.php` | `Auth/EmailVerificationTest.cs` | `Email_Verification_Screen_Can_Be_Rendered`, `Email_Can_Be_Verified`, `Email_Is_Not_Verified_With_Invalid_Hash`, `Email_Is_Not_Verified_With_Invalid_User_Id`, `Verified_User_Is_Redirected_To_Dashboard_From_Verification_Prompt`, `Already_Verified_User_Visiting_Verification_Link_Is_Redirected_Without_Re_Verifying`, + `Verification_Verify_Route_Is_Rate_Limited_After_Six_Requests` |
| `Auth/PasswordConfirmationTest.php` | `Auth/PasswordConfirmationTest.cs` | `Confirm_Password_Screen_Can_Be_Rendered`, `Password_Confirmation_Requires_Authentication`, + `Confirmed_Password_Status_Returns_False_When_Missing`, `Confirmed_Password_Status_Returns_True_When_Fresh`, `Confirmed_Password_Status_Returns_False_When_Expired` |
| `Auth/PasswordResetTest.php` | `Auth/PasswordResetTest.cs` | `Reset_Password_Link_Screen_Can_Be_Rendered`, `Reset_Password_Link_Can_Be_Requested`, `Reset_Password_Screen_Can_Be_Rendered`, `Password_Can_Be_Reset_With_Valid_Token`, `Password_Cannot_Be_Reset_With_Invalid_Token` |
| `Auth/RegistrationTest.php` | `Auth/RegistrationTest.cs` | `Registration_Screen_Can_Be_Rendered`, `New_Users_Can_Register` |
| `Auth/TwoFactorChallengeTest.php` | `Auth/TwoFactorChallengeTest.cs` | `Two_Factor_Challenge_Redirects_To_Login_When_Not_Authenticated`, `Two_Factor_Challenge_Can_Be_Rendered` |
| `Auth/VerificationNotificationTest.php` | `Auth/VerificationNotificationTest.cs` | `Sends_Verification_Notification`, `Does_Not_Send_Verification_Notification_If_Email_Is_Verified`, + `Verification_Notification_Is_Rate_Limited_After_Six_Requests` |
| `Settings/ProfileUpdateTest.php` | `Settings/ProfileUpdateTest.cs` | `Profile_Page_Is_Displayed`, `Profile_Information_Can_Be_Updated`, `Email_Verification_Status_Is_Unchanged_When_The_Email_Address_Is_Unchanged`, `User_Can_Delete_Their_Account`, `Correct_Password_Must_Be_Provided_To_Delete_Account` |
| `Settings/SecurityTest.php` | `Settings/SecurityTest.cs` | `Security_Page_Is_Displayed`, `Password_Can_Be_Updated`, `Correct_Password_Must_Be_Provided_To_Update_Password`, `Security_Page_Requires_Password_Confirmation_When_Enabled`, `Security_Page_Does_Not_Require_Password_Confirmation_When_Disabled`, `Security_Page_Renders_Without_Two_Factor_When_Feature_Is_Disabled`, + `Password_Update_Is_Rate_Limited_After_Six_Requests` |
| *(LaraNet security additions)* | `Security/SecurityHardeningTest.cs` | `Full_TwoFactor_Lifecycle_Encrypts_At_Rest_And_Enforces_Single_Use_Codes`, `Two_Factor_Challenge_Is_Rate_Limited_After_Five_Failed_Attempts`, `Production_Boot_Fails_Clearly_When_AppKey_Is_Missing` |

## Intentional security & architecture deltas

| Area | Laravel 12 kit | LaraNet M27 | Reason |
|---|---|---|---|
| CDN fonts | `fonts.bunny.net`, `rsms.me` | Local/system font stack | Security: zero external CDN loads |
| TOTP secret entropy | 80-bit (16 Base32 chars) | 160-bit (20 random bytes, 32 Base32 chars) | Security: RFC 4226 §4 / RFC 6238 |
| Route helpers | `@laravel/vite-plugin-wayfinder` | Static typed `resources/js/routes/*` & `actions/*` | Zero PHP/build-plugin coupling |
| Native AOT | N/A | Framework & 2FA AOT-clean (`LaraNet.TwoFactor.AotProof`); starter kit EF Core app runs JIT | Honest alignment with EF Core AOT status |
| Password reset timebox | 200 ms default | 500 ms (matching `docs/parity/auth.md`) | Reduces timing side-channel |
| User enumeration | `passwords.user` / `passwords.sent` | Same (`docs/parity/auth.md`) | Parity with Laravel kit; opt-in switch documented |
| Remember checkbox JSON | PHP casts `"on"` to `bool` | `FlexibleBoolJsonConverter` on `LoginRequest.Remember` | Handles Reka UI checkbox strings sent over Inertia JSON |

## Verification

- **Framework unit tests:** `TwoFactorTests` (RFC 6238 Appendix B SHA-1 vectors, clock skew window, replay rejection, recovery code single-use, QR SVG), `SqlitePasswordBrokerTests`, `SqliteDatabaseQueueTests`, `SqliteSessionStoreTests`, `SqliteRefreshDatabaseTests`, `RequestAwareFormRequestTests`.
- **Independent QR decoder:** `rsvg-convert` + `zbarimg` decoded 15 generated QR SVGs (versions 1–10 plus non-ASCII UTF-8 ECI) with exact match.
- **Native AOT proof:** `tests/aot/LaraNet.TwoFactor.AotProof` published with zero warnings and passed.
- **Template E2E:** `scripts/dev/test-template.sh` packs all 6 packages to an isolated scratch feed, verifies zero `.env`/empty `APP_KEY=`/zero CDN URLs, runs `npm ci && npx vue-tsc --noEmit && npm run build`, builds both SQLite and PostgreSQL apps with `-warnaserror`, runs `key:generate`, `migrate`, 48/48 generated tests on SQLite and 48/48 on PostgreSQL plus live PostgreSQL HTTP checks (register, logout, login, session reuse), and production missing-`APP_KEY` fail-fast check.
- **Browser E2E:** `scripts/browser/run.sh m27` runs 4 Playwright specs against a freshly generated `laranet-vue` app and Mailpit (`19390`/`19391`) covering register, Mailpit verification, appearance, profile update, email change resetting verification, password confirmation & update, wrong/right password account deletion, full 2FA lifecycle (QR, secret, TOTP confirm, TOTP challenge, recovery-code challenge, regeneration, disable), remember me, logout, forgot/reset password via Mailpit, and login throttling.
