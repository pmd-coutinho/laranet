# Configuration

LaraNet loads configuration the way Laravel 12 does: a `.env` file with phpdotenv's rules, configuration files that read it through `env()`, a repository with dot notation, and `config:cache` for production. For the API-by-API comparison see the [console parity table](../parity/console.md#configuration-config-config); the reasons behind the differences are in the [M22 decision record](../decisions/2026-12-17-m22-console.md).

## The base path

The application's root is where `.env`, `storage/` and `bootstrap/cache/` live. It is `LARANET_BASE_PATH` when set, else the current directory; set it in code with `WithBasePath`:

```csharp
var app = Application.Configure()
    .WithBasePath(AppContext.BaseDirectory)
    .Build(args);
```

## The `.env` file

Loading `.env` is opt-in. Call `WithEnvironmentFile()` on the builder and LaraNet reads it as Laravel does:

```csharp
var app = Application.Configure()
    .WithEnvironmentFile()
    .Build(args);
```

Without it, configuration comes from the real environment and `appsettings.json` only, as before M22. Laravel always loads `.env`; LaraNet asks because an existing application may have a `.env` it never read (a docker-compose file, say), and that file may not be valid for phpdotenv.

```dotenv
APP_NAME="Billing"
APP_ENV=local
APP_DEBUG=true
APP_KEY=base64:...
APP_URL=http://localhost

DB_HOST=127.0.0.1
DB_URL="postgres://${DB_HOST}/billing"   # interpolation from earlier lines and the real environment
export MAIL_FROM=hello@example.com       # export is allowed
WELCOME="Line one
Line two"                                # double-quoted values can span lines
```

The parser is a port of `vlucas/phpdotenv` 5.8: the same quoting (escapes such as `\n` and `\"` work only in double quotes), comments, `export`, `${VAR}` interpolation, multiline values and error messages. A variable that is already set (in the real environment, by Docker or systemd) is never overwritten: **the real environment wins**.

The file is chosen as Laravel chooses it:

1. `.env.{name}` when the command line has `--env={name}` and that file exists;
2. else `.env.{APP_ENV}` when `APP_ENV` is set (in the real environment) and that file exists;
3. else `.env`. A missing file is not an error.

An invalid file stops the application with "The environment file is invalid!" and the parser's message. Under `Build(args)` the server refuses to start and every console command prints the message and exits with code 1. A container that gets everything from its environment simply leaves `WithEnvironmentFile()` out.

## `env()`

`Env.Get(key, default)` is Laravel's `env()`. It converts the strings `true`, `(true)`, `false`, `(false)`, `empty`, `(empty)`, `null` and `(null)`, and strips one pair of surrounding quotes; everything else, numbers included, stays a string.

```csharp
Env.Get("APP_DEBUG", false);   // true (bool) for APP_DEBUG=true
Env.Get("QUEUE_RETRIES", 3);   // "5" (string) for QUEUE_RETRIES=5
Env.GetOrFail("APP_KEY");      // throws when the variable is not set
Env.String("MAIL_FROM");       // typed helpers: Env.String, Env.Bool, Env.Int
```

As in Laravel, call `env()` only from configuration files. Once the configuration is cached, `.env` is not read at all, so `env()` elsewhere sees only real environment variables.

## Configuration files

A configuration file is a class that returns a tree built from `env()`. Give it `IConfigFile` in its own base list (not through a base class), and the source generator registers it; no reflection is involved:

```csharp
public sealed class ServicesConfig : IConfigFile
{
    public static string Name => "services";

    public static ConfigTree Define() => new()
    {
        ["stripe"] = new ConfigTree
        {
            ["key"] = Env.Get("STRIPE_KEY"),
            ["secret"] = Env.Get("STRIPE_SECRET"),
            ["webhook"] = new ConfigTree { ["tolerance"] = Env.Get("STRIPE_WEBHOOK_TOLERANCE", 300) },
        },
        ["regions"] = new List<object?> { "eu", "us" },
    };
}
```

Or add one on the builder: `.WithConfigFile("services", () => new ConfigTree { ... })`.

The framework's `app` file (`app.name`, `app.env`, `app.debug`, `app.url`, `app.timezone`, `app.locale`, `app.key`, `app.previous_keys`, `app.maintenance.driver` and the others Laravel 12 has) is merged under yours: define `app` yourself and only the keys you give replace the defaults. The legacy `appsettings.json` values of `AppConfig` are copied in under dot notation (`Section:Key` becomes `Section.Key`), below the configuration files.

### `config/*.json`

Every `*.json` file directly in `config/` under the base path is loaded too, as Laravel loads `config/*.php`. The file name is the top-level key and the file holds that key's own tree, with no wrapper: `config/pulse.json` sets `pulse.path`, `pulse.ingest.driver` and so on. A dot in a name nests it (`services.mail.json` sets `services.mail.*`). The files are JSON with comments and trailing commas allowed, and a file that wraps itself (`{"pulse": {...}}`) is refused because it would become `pulse.pulse.*`.

Where Laravel calls `env()`, write an object with `$env` and an optional `default`:

```json
{
  "enabled": {"$env": "PULSE_ENABLED", "default": null},
  "ingest": { "driver": {"$env": "PULSE_INGEST_DRIVER", "default": "storage"}, "buffer": 5000 }
}
```

A set variable is read through [`env()`](#env) and converted the same way (`true`, `(false)`, `null`, `empty`, one pair of quotes), so it arrives as a string or a keyword's value; an unset one gives the `default` (`null` when there is none). The object may hold only those two keys. A literal value in the file is used as written.

**Order, later wins:** the framework's defaults, `appsettings.json` values, `IConfigFile` classes, `config/*.json`, then options set in code (`AddPulse(o => ...)`, `AddTelescope(o => ...)` and the like, which run last). Nested trees merge key by key; a scalar, a list or `null` replaces the value below it.

`config:cache` includes the JSON, with every `$env` already resolved. A cached configuration is loaded instead of the files, as it is instead of `.env`: editing `config/*.json` afterwards changes nothing until `config:clear` or another `config:cache`. Native AOT is unaffected (the loader uses `JsonDocument`, no reflection).

It is a startup read, so it must be safe: only files directly in `config/` are read, names are letters, digits, `_`, `-` and dots that nest, every path is resolved to its real location first, so a symbolic link must stay inside the config folder whatever folder it passes through (a linked `config` folder must stay inside the base path; the Kubernetes ConfigMap layout of `..data` links loads), a file is at most 1 MiB and 32 levels deep, and invalid JSON stops startup with `config/<file> is not valid JSON at line N, position M`. Invalid UTF-8, a number outside the range of a double (`1e400`), a duplicate key (`the key [x] appears twice`), a non-object root, a repeated `$env` or `default` in an env object and a wrapped file also stop startup, each naming the file. A message quotes at most a fixed token such as `true` or one character of the file, never its text, so a secret in a broken file is not printed. Deploy the folder with the application: the starter kit's project file copies `config/**/*.json` to the output.

**Upgrading an application whose `config/*.json` files were reference copies.** Applications generated by earlier starter kits have `config/app.json`, `auth.json`, `cache.json`, `database.json`, `fortify.json`, `mail.json`, `queue.json` and `session.json` with literal values (`"env": "local"`, `"debug": true`, a literal session driver and connection). Those files used to change nothing; now they would win over `.env` and the environment, so LaraNet refuses to start (the server and every console command, `about` included) when a file is one of them (`app.json`: `name`, `env`, `debug`, `url`, `locale` and `fallback_locale` all written as literals, whatever their values; the other seven: the same settings as the old kit wrote, nothing added or changed), naming the file and the fix: replace it with the current starter kit's file, whose values are `{"$env": "NAME", "default": ...}`, or delete it. It also refuses any `config/app.json` that sets `env` or `debug` to a literal that differs from `APP_ENV` (or `DOTNET_ENVIRONMENT` / `ASPNETCORE_ENVIRONMENT`) or `APP_DEBUG`: write `"env": {"$env": "APP_ENV", "default": "production"}` or delete the key. Files you wrote yourself are loaded as they are, whatever keys they hold (a `session.json` with `driver` and `lifetime`, `password_timeout`, a `queue.json` database connection, `reset_passwords`), and so is an edited copy of the old `auth`, `cache`, `database`, `fortify`, `mail`, `queue` or `session` file; only an unchanged copy of those is refused. An `app.json` that writes all six values as literals is refused whatever they say (the current kit reads each with `$env`). With no environment variable set at all, a literal `env` or `debug` in `config/app.json` is used as written (there is nothing to contradict), so run `config:cache` with the deployment's `APP_ENV` (and `APP_DEBUG`) set: the cache keeps the literal, and `config:cache` prints a notice when it did so without `APP_ENV`.

**`PULSE_ENABLED` and `TELESCOPE_ENABLED`** are Laravel's `env('X', true)` followed by PHP's `(bool)`: `false`, `(false)`, `null`, `(null)`, `empty`, `0`, an empty value and `"0"` are off, and everything else is on, including `off`, `no`, `0.0`, `"false"` in quotes and a value with a stray space. (`off` and `no` were off before; check any `.env` that uses them.) Because `off`, `no`, `disabled`, `n`, `f` and a spaced or quoted `false` are almost never meant as "on", LaraNet warns at startup (log, console, `about`) and in `production` keeps the feature off and logs an error instead; see [Pulse](pulse.md#installation) and [Telescope](telescope.md#production-safety-off-by-default). LaraNet differs from Laravel in one place on purpose: with the variable unset and no `enabled` value in the file, Pulse and Telescope are off in `production` (Laravel's default is on everywhere). A literal `true` or `false` in `config/pulse.json` decides alone, `null` leaves the decision to the variable and then to that default (but in a cached configuration the variable is not read again), and `Enabled` set in code wins over all of it. See the [decision record](../decisions/2026-12-22-config-json.md).

## Reading configuration

Inject `ConfigRepository` (Laravel's `config()`):

```csharp
public sealed class CheckoutController(ConfigRepository config)
{
    public Response Show()
    {
        var key = config.String("services.stripe.key");                        // throws unless it is a string
        var tolerance = config.Integer("services.stripe.webhook.tolerance");   // throws unless it is an integer
        var region = config.Get("services.regions.0");                         // list items by index
        var timeout = config.Get("services.stripe.timeout", 30L);              // a default when the key is missing
        return Response.Text($"{key} {tolerance} {region} {timeout}");
    }
}
```

`Get`, `Has`, `String`, `Integer`, `Float`, `Boolean`, `Array`, `List` and `Tree` are one dictionary lookup and allocate nothing, so they are fine on the request path. Integers are `long` and floats `double`, as in PHP; a value read from `.env` is a string unless your file converts it, and `Integer` refuses `"5"` as Laravel's `integer()` does. `Set`, `Prepend` and `Push` change the repository for the rest of the process; use them in boot code and tests.

## The environment

`app.Environment` (also injectable as `ApplicationEnvironment`) is Laravel's `App::environment()`:

```csharp
if (app.Environment.Is("local", "staging")) { ... }   // patterns as Str::is: app.Environment.Is("prod*")
if (app.Environment.IsProduction()) { ... }
var name = app.Environment.Name;                       // --env, else app.env, else "production"
```

## Caching the configuration

```console
$ dotnet Billing.dll config:cache
   INFO  Configuration cached successfully.
$ dotnet Billing.dll config:clear
   INFO  Configuration cache cleared successfully.
$ dotnet Billing.dll config:show services
```

`config:cache` writes `bootstrap/cache/config.json`; while it exists, the application loads it and nothing else, so `.env` and the configuration files are skipped and startup is cheaper. Run it as a deployment step, after the environment is in place, and run `config:clear` (or `config:cache` again) when the configuration changes. The file holds a format name, a version and a SHA-256 of its contents: a file from another LaraNet version, or a damaged one, is refused with a message that says to run `config:clear`, rather than loaded halfway. A value JSON cannot hold (a closure, an object) makes `config:cache` fail with "Your configuration files are not serializable." and leaves no file.

The cache holds every value, `app.key` included, so protect `bootstrap/cache/` as you protect `.env`.

## The application key

`key:generate` writes a new `APP_KEY=base64:...` into `.env`, replacing the line (`--show` prints one instead; `--force` skips the production confirmation). It needs `WithEnvironmentFile()`: an application that does not load `.env` would never read the key, so there it prints one, says to set `APP_KEY` in the environment, and exits 1. `AddAppKey()` reads `app.key` and `app.previous_keys` from the configuration, so a cached configuration carries the key, and falls back to `APP_KEY` and `APP_PREVIOUS_KEYS`.

## Tests

Tests should not change the process environment. Give the builder an in-memory store and its own base path:

```csharp
var app = Application.Configure()
    .WithBasePath(temporaryDirectory)
    .WithEnvironmentStore(new InMemoryEnvironmentStore([new("APP_ENV", "testing")]))
    .Build();
```

## Startup cost

On a Linux x64 machine under JIT, loading a 44-line `.env` and three configuration files added about 8 ms to the first `Build()` of a process (mostly compiling the parser), and the configuration cache about 5.5 ms; warm, the bootstrap takes 0.14 ms from `.env` and 0.03 ms from the cache. The figures and method are in the [decision record](../decisions/2026-12-17-m22-console.md#startup-cost-this-machine-not-a-benchmark).
