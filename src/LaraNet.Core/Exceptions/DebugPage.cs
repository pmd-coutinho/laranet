using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.UserSecrets;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Exceptions;

/// <summary>
/// The debug output of an exception: the JSON keys of Laravel's debug response and a plain HTML page. Rendered only when
/// <see cref="ExceptionHandler.IsDebug"/> is true. Every value is HTML-encoded with Blade's rules; secret-looking
/// headers are masked, the body is never shown, and the value of every secret-named environment variable is replaced
/// wherever it appears.
/// </summary>
internal static partial class DebugPage
{
    internal const string Mask = "********";

    // Environment variable names whose values are secrets (Whoops' debug_hide list, widened).
    private static readonly string[] SecretMarkers = ["KEY", "SECRET", "PASSWORD", "TOKEN", "PASS", "CREDENTIAL", "DSN", "CONNECTION", "AUTH", "PRIVATE", "SALT"];

    // Header names whose values are secrets: these, and any name containing a marker below.
    private static readonly string[] SecretHeaders = ["Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "X-CSRF-TOKEN", "X-XSRF-TOKEN"];
    private static readonly string[] SecretHeaderMarkers = ["token", "secret", "key", "password", "auth", "session", "signature", "credential"];

    [GeneratedRegex(@"^\s*at (?<method>.+?)(?: in (?<file>.+):line (?<line>\d+))?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FrameLine();

    /// <summary>Laravel's debug JSON: <c>message</c>, <c>exception</c>, <c>file</c>, <c>line</c>, <c>trace</c>.</summary>
    public static JsonObject Json(Exception exception, IServiceProvider? services = null)
    {
        var secrets = Secrets(services);
        var frames = Frames(exception, secrets);
        var trace = new JsonArray();
        foreach (var frame in frames)
        {
            trace.Add((JsonNode)new JsonObject
            {
                ["file"] = frame.File,
                ["line"] = frame.Line,
                ["function"] = frame.Function,
                ["class"] = frame.Class,
            });
        }
        var top = frames.FirstOrDefault(static f => f.File is not null);
        return new JsonObject
        {
            ["message"] = Scrub(exception.Message, secrets),
            ["exception"] = exception.GetType().FullName,
            ["file"] = top?.File,
            ["line"] = top?.Line,
            ["trace"] = trace,
        };
    }

    /// <summary>A self-contained HTML page: the exception chain with its frames, and the request without its body.</summary>
    public static string Html(Exception exception, Request request)
    {
        var secrets = Secrets(request.Services);
        var html = new StringBuilder(8 * 1024);
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"robots\" content=\"noindex,nofollow\">");
        html.Append("<title>").Append(E(Scrub(exception.GetType().Name, secrets))).Append("</title>");
        html.Append("<style>body{font:14px/1.5 system-ui,sans-serif;margin:2rem;color:#1f2937}h1{font-size:1.4rem}code,pre{font:13px ui-monospace,monospace}")
            .Append("table{border-collapse:collapse}td,th{border-top:1px solid #e5e7eb;padding:.25rem .75rem;text-align:left;vertical-align:top}")
            .Append(".note{color:#6b7280}</style></head><body><main>");
        html.Append("<p class=\"note\">Debug mode: this page shows because <code>APP_DEBUG</code> is on in a development environment.</p>");

        var depth = 0;
        for (var current = exception; current is not null && depth < 8; current = current.InnerException, depth++)
        {
            html.Append(depth == 0 ? "<h1>" : "<h2>Caused by ").Append(E(current.GetType().FullName ?? current.GetType().Name)).Append(depth == 0 ? "</h1>" : "</h2>");
            html.Append("<p><strong>").Append(E(Scrub(current.Message, secrets))).Append("</strong></p>");
            html.Append("<table><thead><tr><th>#</th><th>Frame</th><th>File</th></tr></thead><tbody>");
            var index = 0;
            foreach (var frame in Frames(current, secrets))
            {
                html.Append("<tr><td>").Append(index++).Append("</td><td><code>")
                    .Append(E(frame.Class is null ? frame.Function : frame.Class + "." + frame.Function)).Append("</code></td><td><code>");
                if (frame.File is not null)
                    html.Append(E(frame.File)).Append(':').Append(frame.Line?.ToString(CultureInfo.InvariantCulture));
                html.Append("</code></td></tr>");
            }
            html.Append("</tbody></table>");
        }

        html.Append("<h2>Request</h2><p><code>").Append(E(request.Method)).Append(' ').Append(E(Scrub(request.Path, secrets)))
            .Append("</code></p><p class=\"note\">The query string and the body are not shown.</p>");
        html.Append("<table><thead><tr><th>Header</th><th>Value</th></tr></thead><tbody>");
        if (request.Raw is { } raw)
        {
            foreach (var header in raw.Headers.OrderBy(static h => h.Key, StringComparer.OrdinalIgnoreCase))
            {
                html.Append("<tr><td>").Append(E(header.Key)).Append("</td><td><code>")
                    .Append(E(IsSecretHeader(header.Key) ? Mask : Scrub(header.Value.ToString(), secrets))).Append("</code></td></tr>");
            }
        }
        html.Append("</tbody></table></main></body></html>");
        return html.ToString();
    }

    internal static bool IsSecretHeader(string name)
    {
        foreach (var secret in SecretHeaders)
        {
            if (string.Equals(secret, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var marker in SecretHeaderMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsSecretVariable(string name)
    {
        foreach (var marker in SecretMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // A configuration key whose value is a secret: a secret-named key (any segment), or any connection string.
    internal static bool IsSecretKey(string key)
        => IsSecretVariable(key) || key.StartsWith("ConnectionStrings", StringComparison.OrdinalIgnoreCase)
            || key.Contains("connectionstrings", StringComparison.OrdinalIgnoreCase);

    // The values to mask, longest first, so a value that contains another is replaced whole. Values shorter than four
    // characters are left: they would mask ordinary text. The sources:
    // - secret-named environment variables;
    // - secret-named keys and every ConnectionStrings value of the application's configuration: ConfigRepository
    //   (config/*.json and .env), AppConfig (appsettings*.json) and an IConfiguration when one is registered;
    // - every value of the entry assembly's user secrets (dotnet user-secrets), whatever its key.
    internal static string[] Secrets(IServiceProvider? services = null)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value && IsSecretVariable(name))
                AddSecret(values, value);
        }
        if (services is not null)
        {
            if (services.GetService<ConfigRepository>() is { } repository)
                AddTree(values, repository.All(), string.Empty);
            if (services.GetService<AppConfig>() is { } appConfig)
            {
                foreach (var (key, value) in appConfig.Values)
                {
                    if (IsSecretKey(key))
                        AddSecret(values, value);
                }
            }
            if (services.GetService<IConfiguration>() is { } configuration)
            {
                foreach (var (key, value) in configuration.AsEnumerable())
                {
                    if (value is not null && IsSecretKey(key))
                        AddSecret(values, value);
                }
            }
        }
        AddUserSecrets(values, services?.GetService<UserSecretsFile>()?.Path);
        var list = values.ToList();
        list.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        return [.. list];
    }

    private static void AddSecret(HashSet<string> values, string? value)
    {
        if (value is not { Length: >= 4 })
            return;
        values.Add(value);
        // The key without its base64: prefix appears in messages too.
        if (value.StartsWith("base64:", StringComparison.Ordinal) && value.Length > 11)
            values.Add(value["base64:".Length..]);
    }

    private static void AddTree(HashSet<string> values, object? node, string path)
    {
        switch (node)
        {
            case ConfigTree tree:
                foreach (var (key, child) in tree)
                    AddTree(values, child, path.Length == 0 ? key : path + "." + key);
                break;
            case List<object?> list:
                foreach (var item in list)
                    AddTree(values, item, path);
                break;
            case string text when IsSecretKey(path):
                AddSecret(values, text);
                break;
        }
    }

    // dotnet user-secrets: the secrets.json of the entry assembly's UserSecretsId. Every value is a secret.
    private static void AddUserSecrets(HashSet<string> values, string? path)
    {
        try
        {
            if (path is null)
            {
                if (System.Reflection.Assembly.GetEntryAssembly() is not { } entry
                    || entry.GetCustomAttributes(typeof(UserSecretsIdAttribute), inherit: false) is not [UserSecretsIdAttribute attribute, ..])
                    return;
                path = PathHelper.GetSecretsPathFromSecretsId(attribute.UserSecretsId);
            }
            if (!File.Exists(path))
                return;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            AddJson(values, document.RootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            // An unreadable secrets file masks nothing more; the page still renders.
        }
    }

    internal static void AddJson(HashSet<string> values, System.Text.Json.JsonElement element)
    {
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    AddJson(values, property.Value);
                break;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    AddJson(values, item);
                break;
            case System.Text.Json.JsonValueKind.String:
                AddSecret(values, element.GetString());
                break;
        }
    }

    internal static string Scrub(string? text, string[] secrets)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        foreach (var secret in secrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
                text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }
        return text;
    }

    private static string E(string? value) => value is null ? string.Empty : HtmlWriter.Encode(value);

    internal sealed record Frame(string? File, int? Line, string Function, string? Class);

    // The frames from the exception's stack trace text: no reflection, so the same in a Native AOT build, where file
    // and line are usually missing.
    internal static List<Frame> Frames(Exception exception, string[] secrets)
    {
        var frames = new List<Frame>();
        if (exception.StackTrace is not { Length: > 0 } stack)
            return frames;
        foreach (var raw in stack.Split('\n'))
        {
            var match = FrameLine().Match(raw.TrimEnd('\r'));
            if (!match.Success)
                continue;
            var method = Scrub(match.Groups["method"].Value, secrets);
            var paren = method.IndexOf('(', StringComparison.Ordinal);
            var name = paren < 0 ? method : method[..paren];
            var dot = name.LastIndexOf('.');
            var function = dot < 0 ? method : method[(dot + 1)..];
            var cls = dot < 0 ? null : name[..dot];
            int? line = match.Groups["line"].Success && int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number
                : null;
            var file = match.Groups["file"].Success ? Scrub(match.Groups["file"].Value, secrets) : null;
            frames.Add(new Frame(file, line, function, cls));
        }
        return frames;
    }
}

/// <summary>Where the debug page reads user secrets from, instead of the entry assembly's <c>UserSecretsId</c> (tests).</summary>
internal sealed record UserSecretsFile(string Path);
