using System.Diagnostics.CodeAnalysis;
using System.Text;
using LaraNet.Core.Configuration;

namespace LaraNet.Core.Cli;

/// <summary>
/// The namespace that generated application code goes in (Laravel's <c>$this-&gt;rootNamespace()</c>, which reads the
/// application's namespace from <c>composer.json</c>). Used by the <c>make:*</c> generators and by package installers such
/// as <c>telescope:install</c> and <c>pulse:install</c>.
/// </summary>
public static class ApplicationNamespace
{
    /// <summary>
    /// The application's root namespace: <c>&lt;RootNamespace&gt;</c> of the project file in the base path (else the nearest
    /// <c>Directory.Build.props</c> at or above it), else the project file's name, else the base folder's name. A name taken
    /// from a file or folder is made a valid namespace the way <c>dotnet new</c> does it for the code it generates
    /// (<c>my-app</c> becomes <c>my_app</c>, <c>1app</c> becomes <c>_1app</c>). An empty <c>&lt;RootNamespace&gt;</c> is the
    /// MSBuild default (the project's name); <c>$(MSBuildProjectName)</c> is expanded. Throws
    /// <see cref="InvalidOperationException"/> when no namespace can be found that would compile: see <see cref="TryRoot"/>.
    /// </summary>
    public static string Root(ApplicationPaths paths) =>
        TryRoot(paths, out var root, out var error) ? root : throw new InvalidOperationException(error);

    /// <summary>
    /// <see cref="Root"/> without throwing: false, with a message for the user, when generated code would not compile or the
    /// namespace is ambiguous: an explicit <c>&lt;RootNamespace&gt;</c> that is not a valid C# namespace or that uses an
    /// MSBuild expression or condition LaraNet cannot evaluate, several project files in the folder, or a project file or
    /// <c>Directory.Build.props</c> that is not well-formed XML. Callers must check this before they write any file.
    /// </summary>
    public static bool TryRoot(ApplicationPaths paths, [NotNullWhen(true)] out string? root, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(paths);
        root = null;
        if (!Directory.Exists(paths.BasePath))
        {
            root = SafeNamespace(Path.GetFileName(Path.TrimEndingDirectorySeparator(paths.BasePath)));
            error = null;
            return true;
        }

        var projects = Directory.GetFiles(paths.BasePath, "*.csproj").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
        if (projects.Length > 1)
        {
            error = $"The application folder has {projects.Length} project files ({string.Join(", ", projects.Select(Path.GetFileName))}), so LaraNet cannot tell which one names the application's namespace. " +
                "Keep one project file in the application folder.";
            return false;
        }

        var project = projects.Length == 1 ? projects[0] : null;
        var projectName = project is null ? null : Path.GetFileNameWithoutExtension(project);
        // The project file wins over Directory.Build.props in MSBuild, so it is read first, and the props file (which may hold
        // conditional properties LaraNet cannot evaluate) is consulted only when the project sets no RootNamespace.
        string? raw = null;
        string? source = null;
        if (project is not null)
        {
            if (!TryReadRootNamespace(project, out var fromProject, out error))
                return false;
            if (fromProject is not null)
            {
                raw = fromProject;
                source = Path.GetFileName(project);
            }
        }
        if (raw is null && FindDirectoryBuildProps(paths.BasePath) is { } propsPath)
        {
            if (!TryReadRootNamespace(propsPath, out raw, out error))
                return false;
            if (raw is not null)
                source = Path.GetFileName(propsPath);
        }

        // Empty or whitespace is the MSBuild default for RootNamespace: the project's name.
        if (raw is null || raw.Trim().Length == 0)
        {
            root = SafeNamespace(projectName ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(paths.BasePath)));
            error = null;
            return true;
        }

        var value = raw.Trim();
        if (value.Contains("$(MSBuildProjectName)", StringComparison.Ordinal))
        {
            if (projectName is null)
            {
                error = $"The <RootNamespace> \"{value}\" in {source} uses $(MSBuildProjectName), but the application folder has no project file. Set a literal namespace such as My.App.";
                return false;
            }
            value = value.Replace("$(MSBuildProjectName)", SafeNamespace(projectName), StringComparison.Ordinal);
        }
        if (value.Contains("$(", StringComparison.Ordinal) || value.Contains("@(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal))
        {
            error = $"The <RootNamespace> \"{raw.Trim()}\" in {source} uses an MSBuild expression that LaraNet cannot evaluate. Set a literal namespace such as My.App.";
            return false;
        }
        if (!IsValidNamespace(value))
        {
            error = $"The <RootNamespace> \"{value}\" in {source} is not a valid C# namespace; generated code would not compile. Set it to a namespace such as My.App.";
            return false;
        }
        root = value;
        error = null;
        return true;
    }

    /// <summary>MSBuild's lookup: the nearest <c>Directory.Build.props</c> in the folder or one of its parents.</summary>
    private static string? FindDirectoryBuildProps(string basePath)
    {
        for (var directory = new DirectoryInfo(basePath); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "Directory.Build.props");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static bool TryReadRootNamespace(string file, out string? value, [NotNullWhen(false)] out string? error)
    {
        value = null;
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = $"{Path.GetFileName(file)} could not be read: {e.Message}";
            return false;
        }
        if (!MsBuildFile.TryReadRootNamespace(text, out value, out var problem))
        {
            error = $"{Path.GetFileName(file)} is not well-formed XML ({problem}); LaraNet cannot read the application's namespace from it. Fix the file and run the command again.";
            value = null;
            return false;
        }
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
