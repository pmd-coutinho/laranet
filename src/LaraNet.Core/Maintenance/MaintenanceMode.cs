using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaraNet.Core.Cache;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using Microsoft.Net.Http.Headers;

namespace LaraNet.Core.Maintenance;

/// <summary>What <c>down</c> stores (Laravel's down-file payload).</summary>
public sealed record MaintenanceModeData
{
    /// <summary>Paths that keep working (the middleware's <c>Except</c> list when <c>down</c> ran).</summary>
    public IReadOnlyList<string> Except { get; init; } = [];

    /// <summary>Where every other request is redirected, or null.</summary>
    public string? Redirect { get; init; }

    /// <summary>The <c>Retry-After</c> value: seconds, or an HTTP date.</summary>
    public string? Retry { get; init; }

    /// <summary>The <c>Refresh</c> header value.</summary>
    public string? Refresh { get; init; }

    /// <summary>The path that sets the bypass cookie, or null.</summary>
    public string? Secret { get; init; }

    public int Status { get; init; } = 503;

    /// <summary>The prerendered page (<c>--render</c>), or null for the framework's error page.</summary>
    public string? Template { get; init; }

    /// <summary>The payload as Laravel writes it (<c>json_encode($payload, JSON_PRETTY_PRINT)</c>).</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, IndentSize = 4, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("except");
            foreach (var path in Except)
                writer.WriteStringValue(path);
            writer.WriteEndArray();
            WriteString(writer, "redirect", Redirect);
            if (Retry is not null && int.TryParse(Retry, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                writer.WriteNumber("retry", seconds);
            else
                WriteString(writer, "retry", Retry);
            WriteString(writer, "refresh", Refresh);
            WriteString(writer, "secret", Secret);
            writer.WriteNumber("status", Status);
            WriteString(writer, "template", Template);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
            writer.WriteNull(name);
        else
            writer.WriteString(name, value);
    }

    /// <summary>Reads a payload written by <see cref="ToJson"/> (or by Laravel).</summary>
    public static MaintenanceModeData FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new MaintenanceModeData
        {
            Except = root.TryGetProperty("except", out var except) && except.ValueKind == JsonValueKind.Array
                ? [.. except.EnumerateArray().Select(static e => e.GetString() ?? "")]
                : [],
            Redirect = Text(root, "redirect"),
            Retry = Text(root, "retry"),
            Refresh = Text(root, "refresh"),
            Secret = Text(root, "secret"),
            Status = root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number ? status.GetInt32() : 503,
            Template = Text(root, "template"),
        };
    }

    private static string? Text(JsonElement root, string name)
        => !root.TryGetProperty(name, out var value) ? null : value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "1",
            _ => null,
        };
}

/// <summary>Where the application records that it is down (Laravel's <c>MaintenanceMode</c> contract).</summary>
public interface IMaintenanceMode
{
    /// <summary>Takes the application down.</summary>
    ValueTask ActivateAsync(MaintenanceModeData data, CancellationToken ct = default);

    /// <summary>Brings it back up.</summary>
    ValueTask DeactivateAsync(CancellationToken ct = default);

    /// <summary>True while it is down.</summary>
    ValueTask<bool> ActiveAsync(CancellationToken ct = default);

    /// <summary>The payload <c>down</c> stored, or null when up.</summary>
    ValueTask<MaintenanceModeData?> DataAsync(CancellationToken ct = default);

    /// <summary>A synchronous <see cref="ActiveAsync"/> for the scheduler's checks.</summary>
    bool Active() => ActiveAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>
/// The default driver: <c>storage/framework/down</c>, one server's file (Laravel's <c>FileBasedMaintenanceMode</c>).
/// Laravel checks the file on every request; this driver remembers the answer for one second, so the check costs no
/// system call per request. <c>down</c> and <c>up</c> through this instance take effect at once; from another process
/// (a separate <c>artisan down</c>) within a second.
/// </summary>
public sealed class FileMaintenanceMode(ApplicationPaths paths) : IMaintenanceMode
{
    private const long RecheckMilliseconds = 1000;
    private readonly string _filePath = Path.Combine(paths.StoragePath, "framework", "down");
    private long _checkedAt = long.MinValue;
    private volatile bool _active;

    /// <summary>The down file.</summary>
    public string FilePath => _filePath;

    public ValueTask ActivateAsync(MaintenanceModeData data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, data.ToJson(), new UTF8Encoding(false));
        File.Move(temporary, FilePath, overwrite: true);
        Volatile.Write(ref _checkedAt, long.MinValue);
        return ValueTask.CompletedTask;
    }

    public ValueTask DeactivateAsync(CancellationToken ct = default)
    {
        if (File.Exists(FilePath))
            File.Delete(FilePath);
        Volatile.Write(ref _checkedAt, long.MinValue);
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> ActiveAsync(CancellationToken ct = default) => ValueTask.FromResult(Active());

    public bool Active()
    {
        var now = Environment.TickCount64;
        var checkedAt = Volatile.Read(ref _checkedAt);
        if (checkedAt != long.MinValue && now - checkedAt < RecheckMilliseconds)
            return _active;
        _active = File.Exists(_filePath);
        Volatile.Write(ref _checkedAt, now);
        return _active;
    }

    public ValueTask<MaintenanceModeData?> DataAsync(CancellationToken ct = default)
    {
        try
        {
            return ValueTask.FromResult<MaintenanceModeData?>(MaintenanceModeData.FromJson(File.ReadAllText(FilePath)));
        }
        catch (FileNotFoundException)
        {
            return ValueTask.FromResult<MaintenanceModeData?>(null);
        }
        catch (DirectoryNotFoundException)
        {
            return ValueTask.FromResult<MaintenanceModeData?>(null);
        }
    }
}

/// <summary>
/// The cache driver: the payload under <c>illuminate:foundation:down</c> in a shared store, so <c>down</c> on one server
/// takes them all down (Laravel's <c>CacheBasedMaintenanceMode</c>).
/// </summary>
public sealed class CacheMaintenanceMode(CacheManager cache, string? store = null, string key = "illuminate:foundation:down") : IMaintenanceMode
{
    private CacheRepository Store => cache.Store(store);

    public async ValueTask ActivateAsync(MaintenanceModeData data, CancellationToken ct = default)
        => await Store.ForeverAsync(key, data.ToJson(), ct).ConfigureAwait(false);

    public async ValueTask DeactivateAsync(CancellationToken ct = default)
        => await Store.ForgetAsync(key, ct).ConfigureAwait(false);

    public ValueTask<bool> ActiveAsync(CancellationToken ct = default) => Store.HasAsync(key, ct);

    public async ValueTask<MaintenanceModeData?> DataAsync(CancellationToken ct = default)
    {
        var json = await Store.GetAsync<string>(key, ct).ConfigureAwait(false);
        return json is null ? null : MaintenanceModeData.FromJson(json);
    }
}

/// <summary>The bypass cookie <c>down --secret</c> hands out (Laravel's <c>MaintenanceModeBypassCookie</c>).</summary>
public static class MaintenanceModeBypassCookie
{
    /// <summary>The cookie's name (Laravel's is <c>laravel_maintenance</c>).</summary>
    public const string Name = "laranet_maintenance";

    /// <summary>The value: base64 of <c>{"expires_at": t, "mac": hmac_sha256(t, secret)}</c>, valid 12 hours.</summary>
    public static (string Value, DateTimeOffset ExpiresAt) Create(string secret, DateTimeOffset now)
    {
        var expiresAt = now.AddHours(12);
        var timestamp = expiresAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var json = "{\"expires_at\":" + timestamp + ",\"mac\":\"" + Mac(timestamp, secret) + "\"}";
        return (Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), expiresAt);
    }

    /// <summary>True when <paramref name="cookie"/> was made with <paramref name="secret"/> and has not expired.</summary>
    public static bool IsValid(string cookie, string secret, DateTimeOffset now)
    {
        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(cookie));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("expires_at", out var expires) || !root.TryGetProperty("mac", out var mac)
                || mac.ValueKind != JsonValueKind.String)
                return false;
            var text = expires.ValueKind switch
            {
                JsonValueKind.Number => expires.GetRawText(),
                JsonValueKind.String => expires.GetString(),
                _ => null,
            };
            if (text is null || !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var timestamp))
                return false;
            var expected = Encoding.ASCII.GetBytes(Mac(text, secret));
            var given = Encoding.ASCII.GetBytes(mac.GetString() ?? "");
            return CryptographicOperations.FixedTimeEquals(expected, given) && timestamp >= now.ToUnixTimeSeconds();
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return false;
        }
    }

    private static string Mac(string timestamp, string secret)
        => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp)));
}

/// <summary>The paths that stay up during maintenance, set with <c>WithMaintenanceMode(o => o.Except.Add(...))</c>.</summary>
public sealed class MaintenanceOptions
{
    public List<string> Except { get; } = [];
}

/// <summary>
/// Laravel's <c>PreventRequestsDuringMaintenance</c>: while the application is down, answers every request except the
/// excepted paths, the secret path (which sets the bypass cookie) and requests carrying a valid bypass cookie, with the
/// stored status, <c>Retry-After</c> and <c>Refresh</c> headers and the prerendered page, or redirects them. It runs as the
/// first global middleware, so it works the same on raw Kestrel and in the ASP.NET Core adapter.
/// </summary>
public sealed class PreventRequestsDuringMaintenance(IMaintenanceMode mode, MaintenanceOptions options, TimeProvider? time = null) : IMiddleware
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        // The common case, the application is up: no state machine, straight to the next middleware.
        var active = mode.ActiveAsync(request.Aborted);
        if (active.IsCompletedSuccessfully && !active.Result)
            return next(request);
        return HandleSlowAsync(request, next, active);
    }

    private async ValueTask<Response> HandleSlowAsync(Request request, NextMiddleware next, ValueTask<bool> active)
    {
        if (!await active.ConfigureAwait(false) || InExceptArray(request.Path, options.Except))
            return await next(request).ConfigureAwait(false);
        var data = await mode.DataAsync(request.Aborted).ConfigureAwait(false);
        if (data is null)
            return await next(request).ConfigureAwait(false);

        var path = DecodedPath(request.Path);
        if (data.Secret is { } secret && FixedTimeEquals(path, secret))
        {
            var (value, expiresAt) = MaintenanceModeBypassCookie.Create(secret, _time.GetUtcNow());
            var cookie = new SetCookieHeaderValue(MaintenanceModeBypassCookie.Name, value)
            {
                Path = "/",
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Expires = expiresAt,
                MaxAge = TimeSpan.FromHours(12),
            };
            return Response.Redirect("/").WithCookie(cookie.ToString());
        }
        if (data.Secret is { } key && request.Cookie(MaintenanceModeBypassCookie.Name) is { Length: > 0 } given
            && MaintenanceModeBypassCookie.IsValid(given, key, _time.GetUtcNow()))
            return await next(request).ConfigureAwait(false);
        if (data.Redirect is { } redirect)
        {
            var target = redirect == "/" ? redirect : redirect.Trim('/');
            // Laravel redirects to url($redirect), a URL on the application's own origin. "/\evil.example" would become
            // "/\evil.example", which browsers read as the protocol-relative "//evil.example": such a target goes to "/".
            if (target.StartsWith('\\') || target.StartsWith('/'))
                target = "/";
            if (path != target)
                return Response.Redirect(target == "/" ? "/" : "/" + target);
        }
        Response response;
        if (data.Template is { } template)
            response = Response.Html(template, data.Status);
        else if (Web.WebRequests.ExpectsJson(request))
            response = Response.Utf8(Encoding.UTF8.GetBytes("{\n    \"message\": \"" + Web.DefaultHtmlErrorPages.Title(data.Status) + "\"\n}"), "application/json", data.Status);
        else if (request.Services?.GetService(typeof(Web.IHtmlErrorPages)) is Web.IHtmlErrorPages pages)
            response = await Web.HtmlErrorPagesExtensions.RenderPageAsync(pages, data.Status, request, null).ConfigureAwait(false);
        else
            response = new Web.DefaultHtmlErrorPages().Render(data.Status, request, null);
        if (data.Retry is { } retry)
            response = response.WithHeader("Retry-After", retry);
        if (data.Refresh is { } refresh)
            response = response.WithHeader("Refresh", refresh);
        return response;
    }

    // Laravel compares the secret path with ===; a constant-time comparison costs nothing here.
    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>Laravel's <c>$request-&gt;path()</c>: no leading or trailing slash, <c>/</c> for the root.</summary>
    private static string DecodedPath(string path)
    {
        var trimmed = Uri.UnescapeDataString(path).Trim('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    /// <summary>Laravel's <c>ExcludesPaths::inExceptArray</c>: <c>$request-&gt;is($except)</c> with <c>*</c> wildcards.</summary>
    internal static bool InExceptArray(string requestPath, IReadOnlyList<string> except)
    {
        if (except.Count == 0)
            return false;
        var path = DecodedPath(requestPath);
        foreach (var pattern in except)
        {
            var p = pattern == "/" ? pattern : pattern.Trim('/');
            if (Matches(p, path))
                return true;
        }
        return false;
    }

    // Str::is: * matches anything, including slashes.
    private static bool Matches(string pattern, string value)
    {
        if (pattern == value)
            return true;
        if (!pattern.Contains('*'))
            return false;
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "\\z";
        return System.Text.RegularExpressions.Regex.IsMatch(value, regex, System.Text.RegularExpressions.RegexOptions.Singleline);
    }
}
