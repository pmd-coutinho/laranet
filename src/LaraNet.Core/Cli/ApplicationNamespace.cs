using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Configuration;

namespace LaraNet.Core.Cli;

/// <summary>
/// The namespace that generated application code goes in (Laravel's <c>$this-&gt;rootNamespace()</c>, which reads the
/// application's namespace from <c>composer.json</c>). Used by the <c>make:*</c> generators and by package installers such
/// as <c>telescope:install</c> and <c>pulse:install</c>.
/// </summary>
public static partial class ApplicationNamespace
{
    [GeneratedRegex(@"<RootNamespace>\s*([^<]*?)\s*</RootNamespace>")]
    private static partial Regex RootNamespaceElement();

    /// <summary>
    /// The application's root namespace: <c>&lt;RootNamespace&gt;</c> of the project file in the base path, else the project
    /// file's name, else the base folder's name. A name taken from a file or folder is made a valid namespace the way
    /// <c>dotnet new</c> does it for the code it generates (<c>my-app</c> becomes <c>my_app</c>, <c>1app</c> becomes
    /// <c>_1app</c>). Throws <see cref="InvalidOperationException"/> when an explicit <c>&lt;RootNamespace&gt;</c> is
    /// not a valid C# namespace.
    /// </summary>
    public static string Root(ApplicationPaths paths) =>
        TryRoot(paths, out var root, out var error) ? root : throw new InvalidOperationException(error);

    /// <summary>
    /// <see cref="Root"/> without throwing: false, with a message for the user, when the project's explicit
    /// <c>&lt;RootNamespace&gt;</c> is not a valid C# namespace (generated code would not compile).
    /// </summary>
    public static bool TryRoot(ApplicationPaths paths, [NotNullWhen(true)] out string? root, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var project = Directory.Exists(paths.BasePath) ? Directory.GetFiles(paths.BasePath, "*.csproj").OrderBy(static p => p, StringComparer.Ordinal).FirstOrDefault() : null;
        if (project is not null)
        {
            var match = RootNamespaceElement().Match(File.ReadAllText(project));
            if (match.Success)
            {
                var value = match.Groups[1].Value;
                if (!IsValidNamespace(value))
                {
                    root = null;
                    error = $"The <RootNamespace> \"{value}\" in {Path.GetFileName(project)} is not a valid C# namespace; generated code would not compile. Set it to a namespace such as My.App.";
                    return false;
                }
                root = value;
                error = null;
                return true;
            }
            root = SafeNamespace(Path.GetFileNameWithoutExtension(project));
            error = null;
            return true;
        }
        root = SafeNamespace(Path.GetFileName(Path.TrimEndingDirectorySeparator(paths.BasePath)));
        error = null;
        return true;
    }

    /// <summary>The namespace of the application's <c>app/Providers</c> folder: <c>{root}.App.Providers</c>.</summary>
    public static string Providers(ApplicationPaths paths) => Root(paths) + ".App.Providers";

    /// <summary><see cref="Providers"/> without throwing; see <see cref="TryRoot"/>.</summary>
    public static bool TryProviders(ApplicationPaths paths, [NotNullWhen(true)] out string? providers, [NotNullWhen(false)] out string? error)
    {
        providers = TryRoot(paths, out var root, out error) ? root + ".App.Providers" : null;
        return providers is not null;
    }

    /// <summary>
    /// A name made a valid namespace as <c>dotnet new</c> does for its <c>sourceName</c>: split on <c>.</c>, every
    /// character that is not a letter, digit or <c>_</c> becomes <c>_</c>, and a segment that is empty or starts with a
    /// digit gets a leading <c>_</c>.
    /// </summary>
    public static string SafeNamespace(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var segments = name.Split('.');
        var builder = new StringBuilder(name.Length + segments.Length);
        for (var s = 0; s < segments.Length; s++)
        {
            if (s > 0)
                builder.Append('.');
            var segment = segments[s];
            if (segment.Length == 0 || char.IsDigit(segment[0]))
                builder.Append('_');
            foreach (var c in segment)
                builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        }
        return builder.ToString();
    }

    /// <summary>True when every <c>.</c>-separated segment is a C# identifier that is not a keyword.</summary>
    public static bool IsValidNamespace(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
            return false;
        foreach (var segment in value.Split('.'))
        {
            if (segment.Length == 0 || !(char.IsLetter(segment[0]) || segment[0] == '_'))
                return false;
            foreach (var c in segment)
            {
                if (!(char.IsLetterOrDigit(c) || c == '_'))
                    return false;
            }
            if (MakeCommands.Reserved.Contains(segment))
                return false;
        }
        return true;
    }
}
