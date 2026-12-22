using System.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace LaraNet.Tests.StarterTemplates;

/// <summary>
/// Instantiates the <c>dotnet new</c> templates from their source folders (an isolated template hive, no packing) and
/// checks every generated file: the template engine only processes <c>#if</c> blocks in file types it knows, so a new
/// app got both the SQLite and the PostgreSQL blocks of <c>.env.example</c>, markers included.
/// </summary>
public sealed partial class TemplateInstantiationTests : IDisposable
{
    private static readonly string Dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";

    private readonly string _work = Directory.CreateTempSubdirectory("laranet-template-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    [GeneratedRegex(@"^\s*(<!--|//|##?)?\s*#(if|else|elseif|elif|endif)\b|#endif", RegexOptions.Multiline)]
    private static partial Regex ConditionalMarker();

    [Fact]
    public void Vue_starter_kit_with_sqlite_has_a_clean_env_example_and_no_conditional_markers()
    {
        var app = Instantiate("laranet-vue", "SqliteApp", "--database", "sqlite");
        AssertNoConditionalMarkers(app);

        var env = Env(app);
        Assert.Equal("sqlite", env["DB_CONNECTION"]);
        Assert.Equal("database/database.sqlite", env["DB_DATABASE"]);
        Assert.DoesNotContain("DB_HOST", env.Keys);
        Assert.DoesNotContain("DB_USERNAME", env.Keys);
        Assert.Equal("", env["APP_KEY"]);
        Assert.Equal("http://localhost:5000", env["APP_URL"]);

        var project = File.ReadAllText(Path.Combine(app, "SqliteApp.csproj"));
        Assert.Contains("Microsoft.EntityFrameworkCore.Sqlite", project);
        Assert.DoesNotContain("Npgsql", project);
        Assert.False(File.Exists(Path.Combine(app, ".env")), "The template must not ship a .env file.");
        var database = File.ReadAllText(Path.Combine(app, "config", "database.json"));
        Assert.Contains("\"sqlite\": {", database);
        Assert.DoesNotContain("pgsql", database);
        // MAIL_AUTO_TLS is not a Laravel variable: the kit keeps the SMTP transport's own reading (off and no are false).
        var provider = File.ReadAllText(Path.Combine(app, "app", "Providers", "AppServiceProvider.cs"));
        Assert.Contains("SmtpOptions.IsTrue(autoTls)", provider);
        Assert.DoesNotContain("IsTruthy(autoTls)", provider);
        // The shipped seeder never creates the well-known Test User in production.
        var seeder = File.ReadAllText(Path.Combine(app, "database", "Seeders", "DatabaseSeeder.cs"));
        Assert.Contains("production", seeder);
        // ... and says why through the logger, not on standard error in the middle of the seeder's progress line.
        Assert.DoesNotContain("Console.Error", seeder);
        Assert.Contains("LogWarning", seeder);
        // The two-factor and registration switches close their routes before any guest or auth check.
        Assert.Contains("FeatureGate.TwoFactor", File.ReadAllText(Path.Combine(app, "routes", "AuthRoutes.cs")));
    }

    [Fact]
    public void Vue_starter_kit_with_postgres_has_a_clean_env_example_and_no_conditional_markers()
    {
        var app = Instantiate("laranet-vue", "PgApp", "--database", "postgres", "--defaultPort", "5123");
        AssertNoConditionalMarkers(app);

        var env = Env(app);
        Assert.Equal("pgsql", env["DB_CONNECTION"]);
        Assert.Equal("127.0.0.1", env["DB_HOST"]);
        Assert.Equal("5432", env["DB_PORT"]);
        Assert.Equal("laranet", env["DB_DATABASE"]);
        Assert.Equal("postgres", env["DB_USERNAME"]);
        Assert.Equal("", env["DB_PASSWORD"]);
        Assert.Equal("", env["APP_KEY"]);
        Assert.Equal("http://localhost:5123", env["APP_URL"]);
        Assert.DoesNotContain("database.sqlite", File.ReadAllText(Path.Combine(app, ".env.example")));

        var project = File.ReadAllText(Path.Combine(app, "PgApp.csproj"));
        Assert.Contains("Npgsql.EntityFrameworkCore.PostgreSQL", project);
        Assert.DoesNotContain("Microsoft.EntityFrameworkCore.Sqlite", project);
        Assert.Contains("using Npgsql;", File.ReadAllText(Path.Combine(app, "app", "Providers", "AppServiceProvider.cs")));
        var database = File.ReadAllText(Path.Combine(app, "config", "database.json"));
        Assert.Contains("\"pgsql\": {", database);
        Assert.DoesNotContain("sqlite", database);
    }

    private static readonly string[] RegistrationFiles =
    [
        "resources/js/pages/auth/Register.vue",
        "resources/js/routes/register/index.ts",
    ];

    private static readonly string[] TwoFactorFiles =
    [
        "resources/js/pages/auth/TwoFactorChallenge.vue",
        "resources/js/components/TwoFactorRecoveryCodes.vue",
        "resources/js/components/TwoFactorSetupModal.vue",
        "resources/js/components/ui/input-otp/index.ts",
        "resources/js/composables/useTwoFactorAuth.ts",
        "resources/js/routes/two-factor/index.ts",
        "resources/js/routes/two-factor/login/index.ts",
    ];

    /// <summary>
    /// <c>--noRegister</c> and <c>--noTwoFactor</c> leave the features out of the app (routes, controllers, requests, pages
    /// and links), not just hidden; each flag works alone and together, and the default keeps both. The generated app's own
    /// tests (run by <c>scripts/dev/test-template.sh</c>) check that <c>/register</c> and the two-factor routes answer 404.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Vue_starter_kit_leaves_out_registration_and_two_factor_when_asked(bool noRegister, bool noTwoFactor)
    {
        var name = $"Kit{(noRegister ? "NoReg" : "")}{(noTwoFactor ? "No2fa" : "")}";
        var options = new List<string>();
        if (noRegister)
            options.Add("--noRegister");
        if (noTwoFactor)
            options.Add("--noTwoFactor");
        var app = Instantiate("laranet-vue", name, [.. options]);
        AssertNoConditionalMarkers(app);

        foreach (var file in RegistrationFiles)
            Assert.Equal(!noRegister, File.Exists(Path.Combine(app, file)));
        foreach (var file in TwoFactorFiles)
            Assert.Equal(!noTwoFactor, File.Exists(Path.Combine(app, file)));

        var authRoutes = File.ReadAllText(Path.Combine(app, "routes", "AuthRoutes.cs"));
        var controllers = File.ReadAllText(Path.Combine(app, "app", "Http", "Controllers", "Auth", "AuthControllers.cs"));
        var requests = File.ReadAllText(Path.Combine(app, "app", "Http", "Requests", "AuthAndSettingsRequests.cs"));
        var pages = File.ReadAllText(Path.Combine(app, "app", "Http", "InertiaPages", "PageModels.cs"));
        var welcome = File.ReadAllText(Path.Combine(app, "resources", "js", "pages", "Welcome.vue"));
        var login = File.ReadAllText(Path.Combine(app, "resources", "js", "pages", "auth", "Login.vue"));
        var jsRoutes = File.ReadAllText(Path.Combine(app, "resources", "js", "routes", "index.ts"));
        var fortify = File.ReadAllText(Path.Combine(app, "config", "fortify.json"));

        Assert.Equal(!noRegister, authRoutes.Contains("\"/register\"", StringComparison.Ordinal));
        Assert.Equal(!noRegister, controllers.Contains("class RegisteredUserController", StringComparison.Ordinal));
        Assert.Equal(!noRegister, requests.Contains("record RegisterRequest", StringComparison.Ordinal));
        Assert.Equal(!noRegister, pages.Contains("\"auth/Register\"", StringComparison.Ordinal));
        Assert.Equal(!noRegister, welcome.Contains("register()", StringComparison.Ordinal));
        Assert.Equal(!noRegister, login.Contains("register()", StringComparison.Ordinal));
        Assert.Equal(!noRegister, jsRoutes.Contains("'/register'", StringComparison.Ordinal));
        Assert.Contains(noRegister ? "CanRegister = false" : "KitConfig.Flag(request.Services, \"fortify.registration\", true)", controllers);
        Assert.Contains($"\"registration\": {(noRegister ? "false" : "true")}", fortify);

        var twoFactorControllers = File.ReadAllText(Path.Combine(app, "app", "Http", "Controllers", "Auth", "TwoFactorControllers.cs"));
        var security = File.ReadAllText(Path.Combine(app, "resources", "js", "pages", "settings", "Security.vue"));
        var provider = File.ReadAllText(Path.Combine(app, "app", "Providers", "AppServiceProvider.cs"));
        Assert.Equal(!noTwoFactor, authRoutes.Contains("/two-factor-challenge", StringComparison.Ordinal));
        Assert.Equal(!noTwoFactor, authRoutes.Contains("/user/two-factor-authentication", StringComparison.Ordinal));
        Assert.Equal(!noTwoFactor, controllers.Contains("urls.Route(\"two-factor.login\")", StringComparison.Ordinal));
        Assert.Equal(!noTwoFactor, twoFactorControllers.Contains("class TwoFactorAuthenticatedSessionController", StringComparison.Ordinal));
        Assert.Equal(!noTwoFactor, requests.Contains("record TwoFactorLoginRequest", StringComparison.Ordinal));
        Assert.Equal(!noTwoFactor, pages.Contains("\"auth/TwoFactorChallenge\"", StringComparison.Ordinal));
        Assert.Equal(!noTwoFactor, security.Contains("TwoFactorSetupModal", StringComparison.Ordinal));
        Assert.Contains($"\"fortify.two_factor_authentication.enabled\", {(noTwoFactor ? "false" : "true")})", provider);
        Assert.Contains($"\"enabled\": {(noTwoFactor ? "false" : "true")}", fortify);
        // The password-confirmation status endpoint is not part of two-factor and stays.
        Assert.Contains("ConfirmedPasswordStatusResponse", twoFactorControllers);
        Assert.Equal(!noTwoFactor, File.Exists(Path.Combine(app, "tests", name + ".Tests", "Feature", "Auth", "TwoFactorChallengeTest.cs")));
    }

    [Fact]
    public void Api_template_has_no_conditional_markers()
    {
        var app = Instantiate("laranet-api", "ApiApp");
        AssertNoConditionalMarkers(app);
        Assert.True(File.Exists(Path.Combine(app, "ApiApp.csproj")));
    }

    private string Instantiate(string template, string name, params string[] options)
    {
        var hive = Path.Combine(_work, "hive");
        Run("new", "install", Path.Combine(RepositoryRoot(), "src", "LaraNet.Templates", "content", template), "--debug:custom-hive", hive);
        var output = Path.Combine(_work, name);
        Run(["new", template, "-n", name, "-o", output, "--debug:custom-hive", hive, .. options]);
        return output;
    }

    private void Run(params string[] arguments)
    {
        var start = new ProcessStartInfo(Dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _work,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(_work, "cli-home");
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"dotnet {string.Join(' ', arguments)} did not finish");
        }
        Assert.True(process.ExitCode == 0, $"dotnet {string.Join(' ', arguments)} failed ({process.ExitCode}):\n{stdout.Result}\n{stderr.Result}");
    }

    private static void AssertNoConditionalMarkers(string app)
    {
        var leftovers = Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories)
            .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && Path.GetExtension(f) is not (".png" or ".ico" or ".jpg" or ".woff" or ".woff2"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetRelativePath(app, f), Line: i + 1, Text: line)))
            .Where(static l => ConditionalMarker().IsMatch(l.Text))
            .Select(static l => $"{l.File}:{l.Line}: {l.Text}")
            .ToList();
        Assert.True(leftovers.Count == 0, "Template conditionals left in the generated app:\n" + string.Join('\n', leftovers));
    }

    private static Dictionary<string, string> Env(string app)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Path.Combine(app, ".env.example")))
        {
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            Assert.True(equals > 0, $"Not a KEY=value line in .env.example: {line}");
            // Each key once: a second DB_CONNECTION (both database blocks) is the bug this pins.
            Assert.True(values.TryAdd(line[..equals], line[(equals + 1)..]), $"Duplicate key in .env.example: {line[..equals]}");
        }
        return values;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
