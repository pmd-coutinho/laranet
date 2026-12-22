using System.Data.Common;
using LaraNet.Core.Configuration;

namespace LaraNet.Pulse;

/// <summary>
/// Configuration for <c>LaraNet.Pulse</c> (mirroring <c>config/pulse.php</c> in Laravel Pulse v1.12.0).
/// Off by default in <c>production</c> unless explicitly enabled via <see cref="Enabled"/> or <c>PULSE_ENABLED=true</c>.
/// </summary>
public sealed class PulseOptions
{
    /// <summary>Explicit override. When <c>null</c>, defaults to <c>false</c> in production and <c>true</c> in local/testing environments.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Optional hostname restriction for the Pulse dashboard. Requests for other hosts receive 404.</summary>
    public string? Domain { get; set; }

    /// <summary>URI prefix for the dashboard and its APIs. Defaults to <c>"pulse"</c>.</summary>
    public string Path { get; set; } = "pulse";

    /// <summary>Ingest driver: <c>"storage"</c> (default), <c>"redis"</c>, or <c>"null"</c>.</summary>
    public string IngestDriver { get; set; } = "storage";

    /// <summary>Bounded in-memory buffer capacity. Defaults to 5000 (matching Laravel Pulse's <c>ingest.buffer</c>).</summary>
    public int IngestBuffer { get; set; } = 5000;

    /// <summary>Maximum items written per storage/ingest chunk. Defaults to 1000.</summary>
    public int ChunkSize { get; set; } = 1000;

    /// <summary>Background buffer flush interval. Defaults to 250 ms.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Initial back-off delay for <c>pulse:work</c> and <c>pulse:check</c> after a transient Redis/database outage. Defaults to 250 ms and backs off exponentially up to 5 s (matching the 5 s beat interval).</summary>
    public TimeSpan WorkerRetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Retention window for trimming old rows. Defaults to 7 days.</summary>
    public TimeSpan TrimKeep { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Trim lottery (chances out of denominator). Defaults to (1, 1000).</summary>
    public (int Chances, int OutOf) TrimLottery { get; set; } = (1, 1000);

    /// <summary>Factory producing an unopened <see cref="DbConnection"/> (PostgreSQL or SQLite) for Pulse storage.</summary>
    public Func<IServiceProvider, DbConnection>? ConnectionFactory { get; set; }

    /// <summary>Hidden query/request parameter names stripped or masked before storage.</summary>
    public HashSet<string> HiddenRequestParameters { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "password_confirmation",
        "_token",
        "token",
        "secret",
        "api_key",
        "access_token",
        "refresh_token",
        "credit_card",
        "cvv",
    };

    /// <summary>Literal secret values (e.g. APP_KEY, connection passwords) scrubbed from recorded keys.</summary>
    public List<string> SecretsToScrub { get; } = [];

    /// <summary>Per-recorder configuration matching Laravel Pulse's <c>recorders</c> array.</summary>
    public PulseRecordersOptions Recorders { get; } = new();

    /// <summary>Resolves whether Pulse is enabled for the given environment and config.</summary>
    public bool ResolveEnabled(string? environmentName, ConfigRepository? config = null)
    {
        if (Enabled.HasValue)
            return Enabled.Value;

        // Read like Laravel's env() booleans (and TELESCOPE_ENABLED): true/1/on/yes switch Pulse on; false/0/off/no,
        // an empty value or anything else switch it off. Set at all, the variable decides, before the config value.
        var envVal = Env.String("PULSE_ENABLED");
        if (envVal is not null)
            return IsTruthy(envVal);

        if (config is not null)
        {
            if (config.Get("pulse.enabled") is bool cfgBool)
                return cfgBool;
            if (config.Get("pulse.enabled") is string cfg && !string.IsNullOrWhiteSpace(cfg))
                return IsTruthy(cfg);
        }

        // Security default: off in production unless explicitly opted in.
        return !string.Equals(environmentName, "production", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsTruthy(string value) => value.Trim().ToLowerInvariant() is "true" or "1" or "on" or "yes";

    /// <summary>Binds <c>pulse.*</c> keys from <see cref="ConfigRepository"/> (an <c>IConfigFile</c> named <c>pulse</c>; LaraNet does not load <c>config/pulse.json</c>).</summary>
    public void ApplyConfig(ConfigRepository? config)
    {
        if (config is null)
            return;

        // pulse.enabled is not copied into Enabled: ResolveEnabled reads it after PULSE_ENABLED, as Laravel's
        // env('PULSE_ENABLED', ...) lets the environment variable win over the config file's default.
        if (config.Get("pulse.domain") is string domain && !string.IsNullOrWhiteSpace(domain))
            Domain = domain;
        if (config.Get("pulse.path") is string path && !string.IsNullOrWhiteSpace(path))
            Path = path.Trim('/');
        if (config.Get("pulse.ingest.driver") is string driver && !string.IsNullOrWhiteSpace(driver))
            IngestDriver = driver;
        if (TryGetInt(config.Get("pulse.ingest.buffer"), out var buf) && buf > 0)
            IngestBuffer = buf;
        if (TryGetInt(config.Get("pulse.storage.database.chunk"), out var chunk) && chunk > 0)
            ChunkSize = chunk;
        if (TryGetInt(config.Get("pulse.recorders.slow_requests.threshold"), out var srMs) && srMs >= 0)
            Recorders.SlowRequests.ThresholdMs = srMs;
        if (TryGetInt(config.Get("pulse.recorders.slow_queries.threshold"), out var sqMs) && sqMs >= 0)
            Recorders.SlowQueries.ThresholdMs = sqMs;
        if (TryGetInt(config.Get("pulse.recorders.slow_jobs.threshold"), out var sjMs) && sjMs >= 0)
            Recorders.SlowJobs.ThresholdMs = sjMs;
        if (TryGetInt(config.Get("pulse.recorders.slow_outgoing_requests.threshold"), out var soMs) && soMs >= 0)
            Recorders.SlowOutgoingRequests.ThresholdMs = soMs;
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
}

public sealed class PulseRecordersOptions
{
    public ServersRecorderOptions Servers { get; } = new();
    public SlowRequestsRecorderOptions SlowRequests { get; } = new();
    public SlowQueriesRecorderOptions SlowQueries { get; } = new();
    public SlowJobsRecorderOptions SlowJobs { get; } = new();
    public SlowOutgoingRequestsRecorderOptions SlowOutgoingRequests { get; } = new();
    public ExceptionsRecorderOptions Exceptions { get; } = new();
    public QueuesRecorderOptions Queues { get; } = new();
    public CacheInteractionsRecorderOptions CacheInteractions { get; } = new();
    public UserRequestsRecorderOptions UserRequests { get; } = new();
    public UserJobsRecorderOptions UserJobs { get; } = new();
}

public sealed class ServersRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public string ServerName { get; set; } = Environment.MachineName;
    public List<string> Directories { get; } = ["/"];
}

public sealed class SlowRequestsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public int ThresholdMs { get; set; } = 1000;
    public Dictionary<string, int> Thresholds { get; } = new(StringComparer.Ordinal);
    public List<string> Ignore { get; } = ["^/pulse($|/)", "^/telescope($|/)"];
}

public sealed class SlowQueriesRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public int ThresholdMs { get; set; } = 1000;
    public Dictionary<string, int> Thresholds { get; } = new(StringComparer.Ordinal);
    public bool Location { get; set; } = true;
    public int? MaxQueryLength { get; set; }
    public List<string> Ignore { get; } =
    [
        @"(?i)\b(?:pulse_entries|pulse_values|pulse_aggregates|telescope_entries|telescope_entries_tags|telescope_monitoring)\b",
    ];
}

public sealed class SlowJobsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public int ThresholdMs { get; set; } = 1000;
    public Dictionary<string, int> Thresholds { get; } = new(StringComparer.Ordinal);
    public List<string> Ignore { get; } = [];
}

public sealed class SlowOutgoingRequestsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public int ThresholdMs { get; set; } = 1000;
    public Dictionary<string, int> Thresholds { get; } = new(StringComparer.Ordinal);
    public List<string> Ignore { get; } = [];
    public Dictionary<string, string> Groups { get; } = new(StringComparer.Ordinal);
}

public sealed class ExceptionsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public bool Location { get; set; } = true;
    public List<string> Ignore { get; } = [];
}

public sealed class QueuesRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public List<string> Ignore { get; } = [];
}

public sealed class CacheInteractionsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public List<string> Ignore { get; } = ["^laravel:pulse:", "^telescope:"];
    public Dictionary<string, string> Groups { get; } = new(StringComparer.Ordinal)
    {
        ["^job-exceptions:.*"] = "job-exceptions:*",
    };
}

public sealed class UserRequestsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public List<string> Ignore { get; } = ["^/pulse($|/)", "^/telescope($|/)"];
}

public sealed class UserJobsRecorderOptions
{
    public bool Enabled { get; set; } = true;
    public double SampleRate { get; set; } = 1.0;
    public List<string> Ignore { get; } = [];
}
