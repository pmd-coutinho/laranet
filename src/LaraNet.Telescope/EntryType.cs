namespace LaraNet.Telescope;

/// <summary>
/// Laravel Telescope entry type identifiers (matching <c>Laravel\Telescope\EntryType</c>).
/// </summary>
public static class EntryType
{
    public const string Batch = "batch";
    public const string Cache = "cache";
    public const string ClientRequest = "client_request";
    public const string Command = "command";
    public const string Dump = "dump";
    public const string Event = "event";
    public const string Exception = "exception";
    public const string Gate = "gate";
    public const string Job = "job";
    public const string Log = "log";
    public const string Mail = "mail";
    public const string Model = "model";
    public const string Notification = "notification";
    public const string Query = "query";
    public const string Redis = "redis";
    public const string Request = "request";
    public const string Schedule = "schedule";
    public const string View = "view";

    public static readonly IReadOnlyList<string> All =
    [
        Request, Command, Schedule, Job, Batch, Cache, Dump, Event, Exception,
        Gate, Log, Mail, Model, Notification, Query, Redis, View, ClientRequest,
    ];

    public static bool IsValid(string? type) =>
        type is not null && All.Contains(type, StringComparer.Ordinal);
}
