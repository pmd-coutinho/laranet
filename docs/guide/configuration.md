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
