using System.Text.RegularExpressions;

namespace LaraNet.Core.Configuration;

/// <summary>
/// The environment the application runs in (Laravel's <c>App::environment()</c>): <c>--env</c> on the command line, else
/// <c>app.env</c>, else <c>production</c>. Registered as a singleton; <c>Application.Environment</c> returns it.
/// </summary>
public sealed class ApplicationEnvironment
{
    public ApplicationEnvironment(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Name = name;
    }

    /// <summary><c>App::environment()</c> with no arguments: the environment's name.</summary>
    public string Name { get; }

    /// <summary>
    /// <c>App::environment('local', 'staging')</c>: true when the name matches any of <paramref name="patterns"/>, each
    /// matched as <c>Str::is</c> does (<c>*</c> matches anything, case-sensitive).
    /// </summary>
    public bool Is(params string[] patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        foreach (var pattern in patterns)
        {
            if (pattern == Name)
                return true;
            if (pattern.Contains('*', StringComparison.Ordinal)
                && Regex.IsMatch(Name, "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "\\z", RegexOptions.Singleline | RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    /// <summary><c>App::isLocal()</c>.</summary>
    public bool IsLocal() => Name == "local";

    /// <summary><c>App::isProduction()</c>.</summary>
    public bool IsProduction() => Name == "production";

    /// <summary><c>App::runningUnitTests()</c>: the environment is <c>testing</c>.</summary>
    public bool RunningUnitTests() => Name == "testing";

    public override string ToString() => Name;
}
