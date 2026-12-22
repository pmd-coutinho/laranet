namespace LaraNet.Core.Configuration;

/// <summary>
/// The starter kit used to ship <c>config/*.json</c> files as "reference copies" that nothing loaded: literal values such as
/// <c>"env": "local"</c> and <c>"debug": true</c>. Now that the framework loads those files, such a leftover would override the
/// environment (<c>APP_ENV=production</c> would run as <c>local</c> with debug on). Startup is refused instead, with the file name
/// and the fix, in two cases: the file is exactly one of those old copies (same settings, nothing added or changed), or it writes <c>app.env</c> / <c>app.debug</c> as a
/// literal that differs from what the environment says.
/// </summary>
internal static class LegacyConfigFiles
{
    private const string Upgrade = "Config files used to be reference copies that LaraNet did not load; it loads them now, and their literal values win over the environment. ";

    public static void Check(string name, string fileName, ConfigTree tree, HashSet<string> literals)
    {
        if (IsOldKitCopy(name, tree, literals))
        {
            throw new InvalidOperationException(
                $"config/{fileName} is a leftover reference copy from an older starter kit. " + Upgrade +
                "Replace it with the current starter kit's file (values read from the environment as {\"$env\": \"NAME\", \"default\": ...}), or delete it.");
        }

        if (name != "app")
            return;
        if (literals.Contains("env") && tree.GetValueOrDefault("env") is string literalEnvironment && EnvironmentSays() is { } environment
            && !string.Equals(literalEnvironment, environment, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"config/{fileName} sets \"env\" to a literal ({Short(literalEnvironment)}) but the environment says {Short(environment)}. " + Upgrade +
                "Write \"env\": {\"$env\": \"APP_ENV\", \"default\": \"production\"}, or delete the key.");
        }
        if (literals.Contains("debug") && tree.GetValueOrDefault("debug") is { } literalDebug && Env.Store.Get("APP_DEBUG") is { } rawDebug
            && Env.IsTruthy(literalDebug) != Env.IsTruthy(Env.Convert(rawDebug)))
        {
            throw new InvalidOperationException(
                $"config/{fileName} sets \"debug\" to a literal but APP_DEBUG says otherwise. " + Upgrade +
                "Write \"debug\": {\"$env\": \"APP_DEBUG\", \"default\": false}, or delete the key.");
        }
    }

    /// <summary>
    /// For <c>config:cache</c>: a note when <c>config/app.json</c> writes <c>env</c> (or <c>debug</c>) as a literal and the environment
    /// that would contradict it is not set here, because the cache then keeps the literal whatever the deployment's variables say.
    /// </summary>
    internal static string? CacheNotice(ApplicationPaths paths)
    {
        var file = Path.Combine(paths.ConfigPath, "app.json");
        try
        {
            if (!File.Exists(file))
                return null;
            var literals = JsonConfigFiles.ParseFile(File.ReadAllBytes(file), "app.json").Literals;
            var keys = new List<string>();
            if (literals.Contains("env") && EnvironmentSays() is null)
                keys.Add("env (APP_ENV is not set)");
            if (literals.Contains("debug") && Env.Store.Get("APP_DEBUG") is null)
                keys.Add("debug (APP_DEBUG is not set)");
            return keys.Count == 0 ? null
                : "config/app.json writes " + string.Join(" and ", keys) + " as a literal, so the cache keeps it whatever the deployment's variables say. "
                + "Run config:cache with the deployment's APP_ENV and APP_DEBUG set, or read them with {\"$env\": ...}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    // The environment the framework would run in without the file: APP_ENV, then the host's environment variables.
    private static string? EnvironmentSays()
        => Env.Store.Get("APP_ENV") is { Length: > 0 } app ? app
            : Env.Store.Get("DOTNET_ENVIRONMENT") is { Length: > 0 } dotnet ? dotnet
            : Env.Store.Get("ASPNETCORE_ENVIRONMENT") is { Length: > 0 } aspnet ? aspnet
            : null;

    private static string Short(string value) => value.Length <= 24 ? "\"" + value + "\"" : "a longer value";

    // The files of the previous starter kit are known exactly (no template conditionals; the only template parameter that changed a
    // file was the port, which only app.json held), so, except for app.json, an old copy is recognised only by holding exactly those settings. Laravel-shaped files an application wrote itself (a session
    // file with "driver" and "lifetime", a queue file with a database connection, password_timeout, ...) are loaded as they are.
    // The literals must match too: the current kit's files resolve to the same values from the environment's defaults, but read them with $env.
    private static bool IsOldKitCopy(string name, ConfigTree tree, HashSet<string> literals)
    {
        // app.json is the dangerous one (env and debug), and the old template rewrote its port (--defaultPort) and people edited its name
        // and url, so it is recognised by shape: the old file wrote all six values as literals, where the current kit reads each with $env.
        if (name == "app")
            return new[] { "name", "env", "debug", "url", "locale", "fallback_locale" }.All(literals.Contains);
        if (!OldKitFiles.TryGetValue(name, out var json))
            return false;
        var old = JsonConfigFiles.ParseFile(System.Text.Encoding.UTF8.GetBytes(json), name + ".json");
        return literals.SetEquals(old.Literals) && Canonical(tree) == Canonical(old.Tree);
    }

    private static readonly Dictionary<string, string> OldKitFiles = new(StringComparer.Ordinal)
    {
        ["auth"] = """{"defaults":{"guard":"web","passwords":"users"},"passwords":{"users":{"provider":"users","table":"password_reset_tokens","expire":60,"throttle":60}},"password_timeout":10800,"timebox_duration":500}""",
        ["cache"] = """{"default":"file","stores":{"array":{"driver":"array"},"file":{"driver":"file","path":"storage/framework/cache/data"}}}""",
        ["database"] = """{"default":"sqlite","connections":{"sqlite":{"driver":"sqlite","database":"database/database.sqlite"},"pgsql":{"driver":"pgsql","host":"127.0.0.1","port":5432,"database":"laranet","username":"postgres","password":""}}}""",
        ["fortify"] = """{"registration":true,"reset_passwords":true,"email_verification":true,"two_factor_authentication":{"enabled":true,"confirm":true,"confirm_password":true}}""",
        ["mail"] = """{"default":"log","from":{"address":"hello@example.com","name":"LaraNet"}}""",
        ["queue"] = """{"default":"database","connections":{"sync":{"driver":"sync"},"database":{"driver":"database","table":"jobs","queue":"default","retry_after":90}}}""",
        ["session"] = """{"driver":"database","lifetime":120,"cookie":"laranet_session","same_site":"lax","lottery":[2,100]}""",
    };

    // A stable text form of a settings tree: keys sorted, every value with its kind, so equal files give equal text.
    private static string Canonical(object? value) => value switch
    {
        null => "null",
        ConfigTree tree => "{" + string.Join(",", tree.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => Quote(p.Key) + ":" + Canonical(p.Value))) + "}",
        string text => Quote(text),
        System.Collections.IEnumerable list => "[" + string.Join(",", list.Cast<object?>().Select(Canonical)) + "]",
        bool flag => flag ? "true" : "false",
        IFormattable number => System.Convert.ToString(number, System.Globalization.CultureInfo.InvariantCulture) + ":" + value.GetType().Name,
        _ => value.ToString() + ":" + value.GetType().Name,
    };

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
