namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// One application the websocket server serves: Reverb's <c>reverb.apps.apps[]</c> entry. Defaults are Reverb's,
/// plus the LaraNet bounds (presence members, send queue) that Reverb does not have.
/// </summary>
public sealed class BroadcastApplication
{
    /// <summary><c>app_id</c>: the HTTP API's <c>/apps/{id}</c>.</summary>
    public required string Id { get; init; }

    /// <summary><c>key</c>: the websocket path <c>/app/{key}</c> and the prefix of channel signatures.</summary>
    public required string Key { get; init; }

    /// <summary><c>secret</c>: signs channel authorizations and HTTP API requests.</summary>
    public required string Secret { get; init; }

    /// <summary><c>allowed_origins</c>: hosts allowed to connect; <c>*</c> allows every origin, <c>*.example.com</c> patterns match as Laravel's <c>Str::is</c>.</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = ["*"];

    /// <summary><c>ping_interval</c> in seconds: how often inactive connections are pinged, and stale ones pruned.</summary>
    public int PingInterval { get; init; } = 60;

    /// <summary><c>activity_timeout</c> in seconds, sent in <c>pusher:connection_established</c>.</summary>
    public int ActivityTimeout { get; init; } = 30;

    /// <summary><c>max_connections</c> on this node; null for no limit (Reverb's default).</summary>
    public int? MaxConnections { get; init; }

    /// <summary><c>max_message_size</c> in bytes, after reassembling fragments. Larger messages close the socket with 1009.</summary>
    public int MaxMessageSize { get; init; } = 10_000;

    /// <summary><c>max_channels_per_connection</c>.</summary>
    public int MaxChannelsPerConnection { get; init; } = 1000;

    /// <summary><c>accept_client_events_from</c>: <c>members</c> (default), <c>all</c>, or anything else to refuse client events.</summary>
    public string AcceptClientEventsFrom { get; init; } = "members";

    /// <summary><c>rate_limiting</c>; disabled by default.</summary>
    public RateLimiting RateLimiting { get; init; } = new();

    /// <summary>LaraNet: users per presence channel. Pusher's limit is 100; Reverb has none. 0 disables the bound.</summary>
    public int MaxPresenceMembers { get; init; } = 100;

    /// <summary>LaraNet: bytes a connection may have queued for sending before it is disconnected as over capacity (4100).</summary>
    public int MaxSendQueueBytes { get; init; } = 1024 * 1024;

    /// <summary>LaraNet: messages a connection may have queued for sending before it is disconnected as over capacity (4100).</summary>
    public int MaxSendQueueMessages { get; init; } = 1000;

    /// <summary>LaraNet: the longest one socket write may take before the connection is aborted.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Reverb's per-app <c>rate_limiting</c> block.</summary>
public sealed class RateLimiting
{
    public bool Enabled { get; init; }

    public int MaxAttempts { get; init; } = 60;

    public int DecaySeconds { get; init; } = 60;

    public bool TerminateOnLimit { get; init; }
}

/// <summary>The server: Reverb's <c>reverb.servers.reverb</c> block plus the apps.</summary>
public sealed class BroadcastServerOptions
{
    /// <summary>The applications served. At least one.</summary>
    public List<BroadcastApplication> Apps { get; } = [];

    /// <summary><c>path</c>: a prefix for every route (<c>/ws</c> makes the socket <c>/ws/app/{key}</c>).</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary><c>max_request_size</c>: the largest HTTP API request body, in bytes.</summary>
    public int MaxRequestSize { get; set; } = 10_000;

    /// <summary>How long shutdown waits for clients to answer the 1001 close frame.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the server checks for inactive and stale connections (Reverb: every 60 s).</summary>
    public TimeSpan MaintenanceInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How often a clustered node refreshes its liveness key and looks for dead nodes.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The clock for activity, pings, rate limits and HTTP API timestamps.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    internal string NormalizedPath => Path.Length == 0 || Path == "/" ? string.Empty : "/" + Path.Trim('/');
}
