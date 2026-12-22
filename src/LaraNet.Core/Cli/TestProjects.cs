using LaraNet.Core.Configuration;

namespace LaraNet.Core.Cli;

/// <summary>
/// Where <c>make:test</c> writes. The starter kits keep their tests in a project of their own (<c>tests/MyApp.Tests</c>, excluded
/// from the application project), so a test generated into <c>tests/Feature</c> next to it would belong to no project; and an
/// application project with no test project at all would not compile a test (no test framework is referenced).
/// </summary>
internal static class TestProjects
{
    internal enum Result
    {
        /// <summary>A test project was found.</summary>
        Found,

        /// <summary>The application has no project file at all: Laravel's plain <c>tests/Feature</c> layout applies.</summary>
        Plain,

        /// <summary>The generator must not write a test (the message says why).</summary>
        Refused,
    }

    internal sealed record Project(string Directory, string Namespace);

    /// <summary>
    /// Whether the test project carries the starter kit's test helper (<c>StarterKitTestApp</c>), which boots the application the way
    /// the kit's own tests do. A feature test generated against it passes as generated.
    /// </summary>
    public static bool HasStarterKitHelper(string projectDirectory)
    {
        foreach (var file in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.TopDirectoryOnly))
        {
            if (File.ReadAllText(file).Contains("class StarterKitTestApp", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static Result Find(ApplicationPaths paths, out Project? project, out string? problem)
    {
        project = null;
        problem = null;
        if (!Directory.Exists(paths.BasePath))
            return Result.Plain;
        var testsFolder = Path.Combine(paths.BasePath, ApplicationFolders.Resolve(paths, "Tests"));
        var found = new List<string>();
        if (Directory.Exists(testsFolder))
        {
            foreach (var directory in Directory.GetDirectories(testsFolder).OrderBy(static d => d, StringComparer.Ordinal))
            {
                if (Directory.GetFiles(directory, "*.csproj").Length > 0)
                    found.Add(directory);
            }
        }
        if (found.Count > 1)
        {
            problem = $"The application has {found.Count} test projects ({string.Join(", ", found.Select(Path.GetFileName))}), so LaraNet cannot tell which one make:test should write to. Write the test file there yourself.";
            return Result.Refused;
        }
        if (found.Count == 1)
        {
            if (!ApplicationNamespace.TryRoot(new ApplicationPaths(found[0]), out var root, out var error))
            {
                problem = error;
                return Result.Refused;
            }
            project = new Project(found[0], root);
            return Result.Found;
        }
        if (Directory.GetFiles(paths.BasePath, "*.csproj").Length == 0)
            return Result.Plain;
        problem = "This application has no test project, so a generated test would not compile (the application project references no test framework). " +
            "Create a test project first (for example tests/MyApp.Tests with xunit and a project reference to the application), then run make:test again.";
        return Result.Refused;
    }
}
