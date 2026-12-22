# `config/*.json` and the `*_ENABLED` switches

**Date:** 2026-12-22
**Status:** Implemented.

## Context

Until now LaraNet read configuration only from `IConfigFile` classes, `.env` and the process environment. The starter kit and
`pulse:install` / `telescope:install` wrote `config/*.json` files that nothing loaded: "reference copies", which looked
like Laravel's `config/*.php` and silently did nothing when edited. `PULSE_ENABLED` and `TELESCOPE_ENABLED` also
accepted `off`, `no` and the like as false, which Laravel does not.

## Decisions

1. **The framework loads `config/*.json`.** Every `*.json` file directly in `{base_path}/config` becomes one top-level
   key named after the file (`pulse.json` is `pulse.*`; `services.mail.json` nests as `services.mail.*`). The file holds
   that key's own tree, with no wrapper key. A file whose only key is its own name (`{"pulse": {...}}`) is refused, because it
   is the old reference-copy shape and would silently become `pulse.pulse.*`.

2. **Merge order, later wins:** framework defaults, legacy `appsettings` values, `IConfigFile` classes, `config/*.json`, then
   options set in code (`AddPulse(o => ...)`, `AddTelescope(o => ...)`, which run after the configuration is applied). Arrays
   of keys merge key by key; scalars, lists and `null` replace what is below them.

3. **Env syntax: `{"$env": "NAME", "default": <any JSON>}`.** It is resolved once at load, through `Env.Get(name, default)`,
   so a set variable converts like Laravel's `env()` (`true`, `(false)`, `null`, `empty`, one pair of quotes) and an unset
   one gives the default (`null` when there is none). The object may hold only those two keys and `NAME` must be a plain
   variable name. `$env` was chosen over `env` because `"env"` is itself a legitimate key (`app.env`). A set variable is
   always a string (or a converted keyword), as in Laravel; numbers in the JSON default stay numbers.

4. **Cache.** `config:cache` stores the merged repository, JSON included, with `$env` already resolved. A cached configuration
   is loaded instead of the files, exactly as it is instead of `.env`, so editing `config/*.json` after `config:cache`
   changes nothing until `config:clear` or a new `config:cache`.

5. **Safety.** Only files directly in `config/` are read (no recursion). A file name must be letters, digits, `_` and `-`
   (dots nest; `..` is refused). A symbolic link is followed only if it stays inside the config folder, and a `config`
   folder that is a link must stay inside the base path. A file is at most 1 MiB and 32 levels deep. Invalid JSON, a duplicate key or
   a non-object root stops startup with `config/<file> ... line N, position M`. Messages carry the parser's reason and
   position, never the file's text (a quoted span is kept only for fixed tokens such as `true`, or one or two characters), so a secret in a broken file
   is not printed. Paths are resolved to their real locations (every link on the way), so a link through a linked sub-folder cannot leave `config/` either, and
   `make:*` writes through real paths for the same reason. Comments, trailing commas and a BOM
   are accepted (JSONC), because the starter kit's templates carry comments.

6. **What reads it.** `PulseOptions` and `TelescopeOptions` (every key `pulse:install` / `telescope:install` write, including
   the recorder and watcher switches), the options the framework already read from `app`, `session`, `cors` and
   the like, and the starter kit's `AppServiceProvider` for `app`, `auth`, `cache`, `database`, `fortify`, `mail`, `queue`
   and `session`. Keys that nothing reads were removed from the kit's files rather than kept as decoration.

7. **`PULSE_ENABLED` and `TELESCOPE_ENABLED` follow Laravel.** Laravel writes `'enabled' => env('PULSE_ENABLED', true)`, so
   the value is `Env::get`'s conversion and then PHP's `(bool)`. That is now exactly what LaraNet does, with the PHP results
   checked against real PHP 8.4 and `illuminate/support` 12 (the test matrix has 31 rows):
   - false: `false`, `(false)`, `null`, `(null)`, `empty`, `(empty)`, `0`, an empty value, `""` and `"0"` (quoted);
   - **true**: `1`, `true`, `(true)`, **`off`, `no`, `0.0`, a lone space, `false ` with a trailing space**, `"false"` in quotes, and anything else not listed above.
   `off` and `no` were false before and are true now. This is Laravel's behaviour and the deliberate change, but it is the risky
   direction: an operator who wrote `PULSE_ENABLED=off` or `TELESCOPE_ENABLED=no` now gets recording **on**, and Telescope then stores
   request payloads, queries with bindings, mail, logs and exceptions in the production database. The dashboards stay behind their gate,
   which is not the point. The review of this change asked for a guard, and it is part of the decision:
   - **Ambiguous negatives** are `off`, `no`, `disabled`, `n`, `f` and `false`, `0`, `null` or `empty` with spaces or quotes around them, in any case, read as
     a string: each is true under the cast and almost never meant as "on".
   - **A warning** is logged at server start and written to standard error at console start, and shown by `about`, saying the value is ON under Laravel's cast
     and to write `false` or `0`.
   - **In `production` the value is an error and the feature stays off.** Nobody writes `off` meaning "on", so this costs no real parity, and it fails closed.
     To turn the feature on in production, write `true` or `1`.
   - Code (`Enabled = ...`) decides over all of it and warns about nothing.
   - **Where LaraNet differs on purpose.** Laravel's default is `true` in every environment. LaraNet keeps its production-off
     safety default: with the variable unset and no configured value, Pulse and Telescope are on only outside `production`
     (Telescope: only in `local`, `development`, `dev`, `testing`, `test`). A variable that is set follows Laravel.
   - In JSON, `"enabled": {"$env": "PULSE_ENABLED", "default": null}` gives that behaviour. In a configuration loaded from the cache, a `null` here is not
     "decide from the variable" any more: the cache already read it, so the variable is not read again and the environment default applies (Laravel would cast
     the cached `null` to off; that differs from LaraNet's production-off default only outside production, and reading a variable set after `config:cache` was the surprise). A literal `true`/`false` in the file decides alone
     (the variable is then ignored). `null` leaves it to the variable and then the environment default. Options set in code win over both.

## Consequences

- A deployment must ship the `config` folder (the kit's csproj copies `config/**/*.json` to the output).
- The files are JSONC, which standard JSON tooling may flag; the kit's templates already needed that for `--noRegister`.
- Fortify's `reset_passwords` and `email_verification` switches are not toggles in the kit (the routes always exist); only
  `registration` and the `two_factor_authentication` keys are live. The `--noRegister` and `--noTwoFactor` template flags still remove the
  code and routes entirely. In a kit that has them, `registration: false` closes `/register` and `two_factor_authentication.enabled: false` closes every
  two-factor route (`/two-factor-challenge`, `/user/two-factor-*`) with a 404 for guests and signed-in users alike, before any guest or auth check, as
  Fortify's missing routes would answer. `confirm` and `confirm_password` set `TwoFactorOptions`.
- The shipped kit seeder creates Laravel's Test User only outside `production`.

## Upgrading applications whose files were reference copies

The starter kit shipped `config/app.json` (`"env": "local"`, `"debug": true`), `auth`, `cache`, `database`, `fortify`, `mail`, `queue` and `session` files as
reference copies from 2026-12-20 until this change. Loaded as they are, they would override `APP_ENV=production` (the app would run as `local` with debug on:
error responses with stack traces, `db:seed` without confirmation, `localhost` URLs in signed links). So loading refuses them, at startup, for the server and
every console command, before anything runs:

- a file that is one of those old copies is refused with the file's name and the fix: replace it with the current kit's file, or delete it. Seven of
  the files (`auth`, `cache`, `database`, `fortify`, `mail`, `queue`, `session`) are recognised only when they are exactly the old kit's file
  (`git show 7da7ca4^:src/LaraNet.Templates/content/laranet-vue/config/<name>.json`): the same settings, every value written out as a literal, nothing
  added or changed (comments, spacing and key order do not matter). They have no template conditionals. A first version of this check looked for
  keys and literals those files hold (`password_timeout`, a literal session `driver` with `lifetime`, `connections.*.driver`, `reset_passwords`), and so
  refused Laravel-shaped files an application wrote itself, such as the example in the sessions guide; such keys are ordinary Laravel configuration and
  must load, and an edited copy of these seven files only sets drivers and connections, so it is the application's own file. `app.json` is different:
  it carries `env` and `debug`, and the old template rewrote its port (`dotnet new laranet-vue --defaultPort 8080` wrote `"url": "http://localhost:8080"`)
  while people edited its `name` and `url`, so an exact match would miss copies that run as `local` with debug on when no environment variable is set.
  `app.json` is therefore recognised by shape: `name`, `env`, `debug`, `url`, `locale` and `fallback_locale` are all literals. The current kit reads each of
  them with `$env`, and a hand-written Laravel-shaped file that reads `env` and `debug` with `$env` loads, so the rule has no false positive for them;
- any `config/app.json` whose `env` or `debug` is a literal that differs from `APP_ENV` (or `DOTNET_ENVIRONMENT` / `ASPNETCORE_ENVIRONMENT`) or `APP_DEBUG` is refused,
  with the fix `{"$env": "APP_ENV", "default": "production"}` or delete the key.

With no environment variable set at all, a literal `env` or `debug` in `config/app.json` is used as written (there is nothing to contradict), so run `config:cache` with the deployment's `APP_ENV` (and `APP_DEBUG`) set: the cache keeps the literal, and `config:cache` prints a notice when it did so without `APP_ENV`. (This is Laravel's own literal semantics: a literal value is the value. The check only compares a literal with an environment that exists.)

Files an application wrote itself are loaded as they are, whatever keys they hold; a file that wraps itself (the old `pulse:install` and `telescope:install` output) is refused as before.
