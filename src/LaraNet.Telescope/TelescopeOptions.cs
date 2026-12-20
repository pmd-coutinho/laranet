using System.Data.Common;
using LaraNet.Core.Configuration;
using LaraNet.Core.Logging;

namespace LaraNet.Telescope;

/// <summary>
/// Configuration for LaraNet Telescope (mirroring Laravel's <c>config/telescope.php</c>).
/// Security override: when <see cref="Enabled"/> is not explicitly set, Telescope is <c>false</c> in
/// <c>production</c> and any non-local environment, and <c>true</c> only in <c>local</c>, <c>development</c>,
/// <c>dev</c>, <c>testing</c>, or <c>test</c>.
/// </summary>
public sealed class TelescopeOptions
{
    /// <summary>
    /// Explicit enable/disable switch. When <c>null</c>, reads <c>TELESCOPE_ENABLED</c> or <c>telescope.enabled</c>;
    /// if still unset, defaults to <c>true</c> only in local/development/testing environments and <c>false</c> in production.
    /// </summary>
    public bool? Enabled { get; set; }

    /// <summary>Optional subdomain restriction (Laravel's <c>domain</c>).</summary>
    public string? Domain { get; set; }

    /// <summary>URL prefix for the dashboard and API (default <c>"telescope"</c>).</summary>
    public string Path { get; set; } = "telescope";

    /// <summary>Storage driver (default <c>"database"</c>).</summary>
    public string Driver { get; set; } = "database";

    /// <summary>Batch insert and prune chunk size (default <c>1000</c>).</summary>
    public int ChunkSize { get; set; } = 1000;

    /// <summary>Bounded in-memory channel capacity (default <c>4096</c>). Overflow drops entries with a counter.</summary>
    public int BufferCapacity { get; set; } = 4096;

    /// <summary>Background writer flush interval (default <c>250 ms</c>).</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Optional connection factory for ADO.NET storage (works with PostgreSQL and SQLite, 100% Native AOT-safe).</summary>
    public Func<IServiceProvider, DbConnection>? ConnectionFactory { get; set; }

    /// <summary>When true, uses the ADO.NET repository directly (required for Native AOT).</summary>
    public bool UseAdoNetStorage { get; set; }

    /// <summary>When non-empty, only requests matching one of these glob patterns are recorded.</summary>
    public List<string> OnlyPaths { get; } = [];

    /// <summary>Request path glob patterns ignored by RequestWatcher.</summary>
    public List<string> IgnorePaths { get; } =
    [
        "telescope*",
        "livewire*",
        "nova-api*",
        "pulse*",
        "_boost*",
        ".well-known*",
    ];

    /// <summary>Command names ignored by CommandWatcher.</summary>
    public List<string> IgnoreCommands { get; } =
    [
        "telescope:prune",
        "telescope:clear",
        "telescope:pause",
        "telescope:resume",
        "telescope:publish",
        "telescope:install",
        "telescope:list",
        "telescope:show",
        "schedule:run",
        "queue:work",
        "queue:listen",
    ];

    /// <summary>Request parameters masked before storage (Laravel defaults + common secret fields).</summary>
    public HashSet<string> HiddenRequestParameters { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "password_confirmation",
        "current_password",
        "_token",
        "token",
        "secret",
        "api_key",
        "access_token",
        "refresh_token",
        "credit_card",
        "card_number",
        "cvv",
        "ssn",
    };

    /// <summary>Request/response headers masked before storage (Laravel defaults + CSRF/cookie/proxy auth headers).</summary>
    public HashSet<string> HiddenRequestHeaders { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization",
        "proxy-authorization",
        "php-auth-pw",
        "cookie",
        "set-cookie",
        "x-csrf-token",
        "x-xsrf-token",
    };

    /// <summary>Response JSON parameters masked before storage.</summary>
    public HashSet<string> HiddenResponseParameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Additional literal secret values (such as <c>APP_KEY</c> or connection strings) that must never reach storage.
    /// Populated automatically from configuration/environment when Telescope starts.
    /// </summary>
    public List<string> SecretsToScrub { get; } = [];

    /// <summary>When true, masks every SQL query binding (even non-secret ones).</summary>
    public bool HideQueryBindings { get; set; }

    /// <summary>Default dark theme for the dashboard (<c>Telescope::night()</c>).</summary>
    public bool NightMode { get; set; }

    /// <summary>Optional CSP nonce applied to dashboard script/style tags (<c>Telescope::cspNonce()</c>).</summary>
    public string? CspNonce { get; set; }

    /// <summary>Ignore internal LaraNet framework events in EventWatcher (Laravel default: true).</summary>
    public bool IgnoreFrameworkEvents { get; set; } = true;

    /// <summary>Optional custom avatar URL resolver (<c>Telescope::avatar()</c>).</summary>
    public Func<string, string?, string?>? AvatarResolver { get; set; }

    /// <summary>Per-watcher configuration matching Laravel's <c>config/telescope.php</c> watchers array.</summary>
    public WatchersOptions Watchers { get; } = new();

    /// <summary>Applies settings from <c>config/telescope.json</c> (via <see cref="ConfigRepository"/>) before explicit code overrides.</summary>
    public void ApplyConfig(ConfigRepository? config)
    {
        if (config is null)
            return;

        if (config.Get("telescope.path") is string path && !string.IsNullOrWhiteSpace(path))
            Path = path.Trim('/');
        if (config.Get("telescope.domain") is string domain && !string.IsNullOrWhiteSpace(domain))
            Domain = domain.Trim();
        if (config.Get("telescope.driver") is string driver && !string.IsNullOrWhiteSpace(driver))
            Driver = driver.Trim();
        if (config.Get("telescope.hide_query_bindings") is bool hideBindings)
            HideQueryBindings = hideBindings;
        else if (config.Get("telescope.hide_query_bindings") is string hideStr && !string.IsNullOrWhiteSpace(hideStr))
            HideQueryBindings = IsTruthy(hideStr);

        if (config.Get("telescope.ignore_paths") is IEnumerable<object?> ignorePaths)
        {
            foreach (var item in ignorePaths)
            {
                if (item is string s && !string.IsNullOrWhiteSpace(s) && !IgnorePaths.Contains(s))
                    IgnorePaths.Add(s);
            }
        }

        if (TryGetDouble(config.Get("telescope.watchers.query.slow_ms"), out var slowMs))
            Watchers.Query.SlowMs = slowMs;
        if (TryGetInt(config.Get("telescope.watchers.request.size_limit_kb"), out var sizeKb) && sizeKb > 0)
            Watchers.Request.SizeLimitKb = sizeKb;
        if (config.Get("telescope.watchers.log.level") is string levelStr &&
            Enum.TryParse<LogSeverity>(levelStr, ignoreCase: true, out var severity))
            Watchers.Log.Level = severity;
    }

    private static bool TryGetDouble(object? value, out double result)
    {
        switch (value)
        {
            case double d: result = d; return true;
            case float f: result = f; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            case decimal m: result = (double)m; return true;
            case string s when double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var parsed):
                result = parsed; return true;
            default:
                result = 0; return false;
        }
    }

    private static bool TryGetInt(object? value, out int result)
    {
        switch (value)
        {
            case int i: result = i; return true;
            case long l when l is >= int.MinValue and <= int.MaxValue: result = (int)l; return true;
            case double d when d is >= int.MinValue and <= int.MaxValue: result = (int)d; return true;
            case string s when int.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var parsed):
                result = parsed; return true;
            default:
                result = 0; return false;
        }
    }

    /// <summary>Resolves whether Telescope is enabled for the given environment and config.</summary>
    public bool ResolveEnabled(string? environment, ConfigRepository? config = null)
    {
        if (Enabled.HasValue)
            return Enabled.Value;

        var envVal = Env.String("TELESCOPE_ENABLED");
        if (!string.IsNullOrWhiteSpace(envVal))
            return IsTruthy(envVal);

        if (config?.Get("telescope.enabled") is bool cfgBool)
            return cfgBool;
        if (config?.Get("telescope.enabled") is string cfgStr && !string.IsNullOrWhiteSpace(cfgStr))
            return IsTruthy(cfgStr);

        // Security default: off in production and any unknown environment; on only in local/dev/testing.
        return IsLocalOrTesting(environment);
    }

    public static bool IsLocalEnvironment(string? environment) =>
        string.Equals(environment, "local", StringComparison.OrdinalIgnoreCase);

    public static bool IsLocalOrTesting(string? environment) =>
        environment is not null && (
            string.Equals(environment, "local", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "development", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "dev", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "testing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(environment, "test", StringComparison.OrdinalIgnoreCase));

    private static bool IsTruthy(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("1", StringComparison.Ordinal) ||
        value.Equals("yes", StringComparison.OrdinalIgnoreCase);
}

public sealed class WatchersOptions
{
    public bool Batch { get; set; } = true;
    public CacheWatcherOptions Cache { get; } = new();
    public ClientRequestWatcherOptions ClientRequest { get; } = new();
    public CommandWatcherOptions Command { get; } = new();
    public DumpWatcherOptions Dump { get; } = new();
    public EventWatcherOptions Event { get; } = new();
    public bool Exception { get; set; } = true;
    public GateWatcherOptions Gate { get; } = new();
    public bool Job { get; set; } = true;
    public LogWatcherOptions Log { get; } = new();
    public bool Mail { get; set; } = true;
    public ModelWatcherOptions Model { get; } = new();
    public bool Notification { get; set; } = true;
    public QueryWatcherOptions Query { get; } = new();
    public bool Redis { get; set; } = true;
    public RequestWatcherOptions Request { get; } = new();
    public bool Schedule { get; set; } = true;
    public bool View { get; set; } = true;
}

public sealed class RequestWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public int SizeLimitKb { get; set; } = 64;
    public HashSet<string> IgnoreHttpMethods { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<int> IgnoreStatusCodes { get; } = [];
}

public sealed class QueryWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public double SlowMs { get; set; } = 100;
    public bool IgnorePackages { get; set; } = true;
    public List<string> IgnorePaths { get; } = [];
}

public sealed class LogWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public LogSeverity Level { get; set; } = LogSeverity.Error;
}

public sealed class CommandWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public List<string> Ignore { get; } = [];
}

public sealed class CacheWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public List<string> Hidden { get; } = [];
    public List<string> Ignore { get; } = ["telescope:*"];
}

public sealed class EventWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public List<string> Ignore { get; } = [];
}

public sealed class GateWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public List<string> IgnoreAbilities { get; } = [];
    public bool IgnorePackages { get; set; } = true;
}

public sealed class ModelWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public bool Hydrations { get; set; } = true;
}

public sealed class ClientRequestWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public int SizeLimitKb { get; set; } = 64;
    public HashSet<string> IgnoreHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DumpWatcherOptions
{
    public bool Enabled { get; set; } = true;
    public bool Always { get; set; }
}
