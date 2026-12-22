using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Pulse;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Scaffolding;

/// <summary>
/// Which folder <c>make:*</c> writes into (<c>app/</c> like the starter kits, <c>App/</c> for older applications) and how the
/// application's root namespace is found. Every refusal must happen before a file is written.
/// </summary>
[Collection("PulseM28")]
public sealed class GeneratorFoldersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-folders-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>True on a case-sensitive file system, where <c>app/</c> and <c>App/</c> can both exist.</summary>
    private bool CaseSensitive()
    {
        var probe = Path.Combine(_root, "CaseProbe");
        Directory.CreateDirectory(probe);
        var sensitive = !Directory.Exists(Path.Combine(_root, "caseprobe"));
        Directory.Delete(probe);
        return sensitive;
    }

    private void Project(string xml = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Shop</RootNamespace></PropertyGroup></Project>", string name = "Shop.csproj")
        => File.WriteAllText(Path.Combine(_root, name), xml);

    private async Task<(int Code, string Output)> RunIn(string baseDirectory, params string[] args)
    {
        await using var services = new ServiceCollection().AddSingleton(new ApplicationPaths(baseDirectory)).BuildServiceProvider();
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await new Artisan(services, MakeCommands.All()).RunAsync(args, output, TextReader.Null);
        return (code, output.Fetch());
    }

    private Task<(int Code, string Output)> Run(params string[] args) => RunIn(_root, args);

    private static string[] Sorted(params string[] values) => values.Order(StringComparer.Ordinal).ToArray();

    private static string[] Files(string directory) => Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(directory, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray()
        : [];

    // ----- folder choice -----

    [Fact]
    public async Task With_neither_folder_a_new_application_gets_app_and_tests()
    {
        Project();
        Assert.Equal(0, (await Run("make:controller", "PhotoController")).Code);
        Assert.Equal(Sorted("Shop.csproj", "app/Http/Controllers/PhotoController.cs"), Files(_root));
        Assert.Contains("namespace Shop.App.Http.Controllers;", File.ReadAllText(Path.Combine(_root, "app/Http/Controllers/PhotoController.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_app_present_every_generator_writes_there_even_when_App_exists_too()
    {
        Project();
        Directory.CreateDirectory(Path.Combine(_root, "app"));
        if (CaseSensitive())
            Directory.CreateDirectory(Path.Combine(_root, "App"));
        TestProject();
        foreach (var command in new string[][]
        {
            new[] { "make:controller", "A/PhotoController" }, ["make:request", "PhotoRequest"], ["make:job", "PhotoJob"], ["make:mail", "PhotoMail"],
            ["make:notification", "PhotoNote"], ["make:policy", "PhotoPolicy"], ["make:test", "PhotoTest"],
        })
            Assert.Equal(0, (await Run(command)).Code);

        Assert.Equal(Sorted("app/Http/Controllers/A/PhotoController.cs", "app/Http/Requests/PhotoRequest.cs", "app/Jobs/PhotoJob.cs", "app/Mail/PhotoMail.cs",
            "app/Notifications/PhotoNote.cs", "app/Policies/PhotoPolicy.cs", "Shop.csproj", "tests/Shop.Tests/Shop.Tests.csproj", "tests/Shop.Tests/Feature/PhotoTest.cs"), Files(_root));
        if (CaseSensitive())
            Assert.Empty(Files(Path.Combine(_root, "App")));
        // The namespace keeps Laravel's segments whatever the folder's case.
        Assert.Contains("namespace Shop.App.Http.Controllers.A;", File.ReadAllText(Path.Combine(_root, "app/Http/Controllers/A/PhotoController.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_only_App_present_every_generator_writes_there()
    {
        if (!CaseSensitive())
            return;
        Project();
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        Directory.CreateDirectory(Path.Combine(_root, "Tests", "Shop.Tests"));
        File.WriteAllText(Path.Combine(_root, "Tests", "Shop.Tests", "Shop.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        foreach (var command in new string[][] { new[] { "make:controller", "PhotoController" }, ["make:job", "PhotoJob"], ["make:test", "PhotoTest"], ["make:test", "MathTest", "--unit"] })
            Assert.Equal(0, (await Run(command)).Code);

        Assert.Equal(Sorted("App/Http/Controllers/PhotoController.cs", "App/Jobs/PhotoJob.cs", "Shop.csproj", "Tests/Shop.Tests/Shop.Tests.csproj", "Tests/Shop.Tests/Feature/PhotoTest.cs", "Tests/Shop.Tests/Unit/MathTest.cs"), Files(_root));
        Assert.False(Directory.Exists(Path.Combine(_root, "app")));
        Assert.False(Directory.Exists(Path.Combine(_root, "tests")));
        Assert.Contains("namespace Shop.App.Http.Controllers;", File.ReadAllText(Path.Combine(_root, "App/Http/Controllers/PhotoController.cs")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../Evil")]
    [InlineData("../../Evil")]
    [InlineData("Admin/../../Evil")]
    [InlineData("..\\Evil")]
    [InlineData("/tmp/laranet-evil/Evil")]
    [InlineData("\\tmp\\laranet-evil\\Evil")]
    [InlineData("C:/laranet-evil/Evil")]
    [InlineData("C:\\laranet-evil\\Evil")]
    [InlineData("~/Evil")]
    [InlineData("./Evil")]
    public async Task A_name_that_tries_to_escape_is_refused_and_nothing_is_written(string name)
    {
        var app = Directory.CreateDirectory(Path.Combine(_root, "site")).FullName;
        Project(name: "Shop.csproj");
        File.Move(Path.Combine(_root, "Shop.csproj"), Path.Combine(app, "Shop.csproj"));
        Directory.CreateDirectory(Path.Combine(app, "app"));

        foreach (var command in new[] { "make:controller", "make:request", "make:job", "make:mail", "make:notification", "make:policy", "make:test" })
        {
            var (code, output) = await RunIn(app, command, name);
            Assert.Equal(1, code);
            Assert.Contains("ERROR", output, StringComparison.Ordinal);
        }

        // Nothing appeared in the application, next to it, or in the folder above it.
        Assert.Equal(["Shop.csproj"], Files(app));
        Assert.Equal(["site/Shop.csproj"], Files(_root));
        Assert.False(File.Exists("/tmp/laranet-evil/Evil.cs"));
    }

    [Fact]
    public void Combine_keeps_every_path_below_the_base_path()
    {
        var paths = new ApplicationPaths(_root);
        Assert.NotNull(ApplicationFolders.Combine(paths, "app/Http/X.cs"));
        Assert.Null(ApplicationFolders.Combine(paths, "../X.cs"));
        Assert.Null(ApplicationFolders.Combine(paths, "app/../../X.cs"));
        Assert.Null(ApplicationFolders.Combine(paths, "/etc/X.cs"));
        Assert.Null(ApplicationFolders.Combine(paths, ".."));
    }

    // ----- application namespace -----

    private (bool Ok, string? Root, string? Error) Namespace(string? folder = null)
    {
        var ok = ApplicationNamespace.TryRoot(new ApplicationPaths(folder ?? _root), out var root, out var error);
        return (ok, root, error);
    }

    [Theory]
    [InlineData("<RootNamespace></RootNamespace>")]
    [InlineData("<RootNamespace>   </RootNamespace>")]
    [InlineData("<RootNamespace>\n  </RootNamespace>")]
    [InlineData("<RootNamespace/>")]
    [InlineData("<RootNamespace />")]
    public void An_empty_RootNamespace_is_the_MSBuild_default_the_project_name(string element)
    {
        Project($"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{element}</PropertyGroup></Project>", "My-Shop.csproj");
        Assert.Equal((true, "My_Shop", null), Namespace());
    }

    [Fact]
    public void A_RootNamespace_in_Directory_Build_props_is_used_and_the_project_overrides_it()
    {
        Project("<Project Sdk=\"Microsoft.NET.Sdk\" />", "Shop.csproj");
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project><PropertyGroup><RootNamespace>Acme.Props</RootNamespace></PropertyGroup></Project>");
        Assert.Equal((true, "Acme.Props", null), Namespace());

        // A props file in a parent folder applies too (MSBuild looks upward), and the project file wins over it.
        var inner = Directory.CreateDirectory(Path.Combine(_root, "src", "Web")).FullName;
        File.WriteAllText(Path.Combine(inner, "Web.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Assert.Equal((true, "Acme.Props", null), Namespace(inner));
        File.WriteAllText(Path.Combine(inner, "Web.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Acme.Web</RootNamespace></PropertyGroup></Project>");
        Assert.Equal((true, "Acme.Web", null), Namespace(inner));

        // An invalid value in the props file is reported with that file's name.
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project><PropertyGroup><RootNamespace>my-app</RootNamespace></PropertyGroup></Project>");
        var (ok, _, error) = Namespace();
        Assert.False(ok);
        Assert.Contains("Directory.Build.props", error, StringComparison.Ordinal);
        Assert.Contains("is not a valid C# namespace", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_project_files_in_the_folder_are_refused_before_anything_is_written()
    {
        Project(name: "A.csproj");
        Project(name: "B.csproj");
        var (ok, _, error) = Namespace();
        Assert.False(ok);
        Assert.Contains("2 project files (A.csproj, B.csproj)", error, StringComparison.Ordinal);

        var (code, output) = await Run("make:controller", "PhotoController");
        Assert.Equal(1, code);
        Assert.Contains("2 project files", output, StringComparison.Ordinal);
        Assert.Equal(["A.csproj", "B.csproj"], Files(_root));
    }

    [Fact]
    public void MSBuildProjectName_is_expanded_and_other_expressions_are_refused()
    {
        Project("<Project><PropertyGroup><RootNamespace>$(MSBuildProjectName)</RootNamespace></PropertyGroup></Project>", "my-app.csproj");
        Assert.Equal((true, "my_app", null), Namespace());
        Project("<Project><PropertyGroup><RootNamespace>Acme.$(MSBuildProjectName)</RootNamespace></PropertyGroup></Project>", "my-app.csproj");
        Assert.Equal((true, "Acme.my_app", null), Namespace());

        Project("<Project><PropertyGroup><RootNamespace>$(Company).App</RootNamespace></PropertyGroup></Project>", "my-app.csproj");
        var (ok, _, error) = Namespace();
        Assert.False(ok);
        Assert.Contains("MSBuild expression that LaraNet cannot evaluate", error, StringComparison.Ordinal);
        Project("<Project><PropertyGroup><RootNamespace>$(MSBuildProjectName.Replace('-', '_'))</RootNamespace></PropertyGroup></Project>", "my-app.csproj");
        Assert.False(Namespace().Ok);
    }

    [Theory]
    [InlineData("<Project><PropertyGroup><RootNamespace>Shop</RootNamespace></PropertyGroup>")]
    [InlineData("<Project><PropertyGroup><RootNamespace>Shop</PropertyGroup></Project>")]
    [InlineData("<Project><PropertyGroup><RootNamespace>Shop</RootNamespace></PropertyGroup></Project></Project>")]
    [InlineData("<Project><!-- never closed <PropertyGroup></PropertyGroup></Project>")]
    [InlineData("<Project Sdk=\"x><PropertyGroup/></Project>")]
    [InlineData("not xml at all")]
    [InlineData("")]
    [InlineData("<Other><PropertyGroup><RootNamespace>Shop</RootNamespace></PropertyGroup></Other>")]
    [InlineData("<Project><PropertyGroup><RootNamespace>Shop</RootNamespace></PropertyGroup></Project>trailing")]
    public async Task A_project_file_that_does_not_parse_is_refused_before_anything_is_written(string xml)
    {
        Project(xml);
        var (ok, root, error) = Namespace();
        Assert.False(ok);
        Assert.Null(root);
        Assert.Contains("Shop.csproj", error, StringComparison.Ordinal);
        Assert.Contains("not well-formed XML", error, StringComparison.Ordinal);

        var (code, output) = await Run("make:controller", "PhotoController");
        Assert.Equal(1, code);
        Assert.Contains("Shop.csproj", output, StringComparison.Ordinal);
        Assert.Equal(["Shop.csproj"], Files(_root));
    }

    [Fact]
    public void A_commented_out_or_conditional_RootNamespace_is_handled_honestly()
    {
        Project("<Project><PropertyGroup><!-- <RootNamespace>Old</RootNamespace> --><RootNamespace><![CDATA[Acme.Cdata]]></RootNamespace></PropertyGroup></Project>", "Shop.csproj");
        Assert.Equal((true, "Acme.Cdata", null), Namespace());
        Project("<Project><PropertyGroup><!-- <RootNamespace>Old</RootNamespace> --></PropertyGroup></Project>", "Shop.csproj");
        Assert.Equal((true, "Shop", null), Namespace());
        // The last one wins, as in MSBuild.
        Project("<Project><PropertyGroup><RootNamespace>First</RootNamespace></PropertyGroup><PropertyGroup><RootNamespace>Second</RootNamespace></PropertyGroup></Project>", "Shop.csproj");
        Assert.Equal((true, "Second", null), Namespace());

        Project("<Project><PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><RootNamespace>Dbg</RootNamespace></PropertyGroup></Project>", "Shop.csproj");
        var (ok, _, error) = Namespace();
        Assert.False(ok);
        Assert.Contains("Condition", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Installers_write_into_App_when_that_is_the_applications_folder()
    {
        if (!CaseSensitive())
            return;
        Project();
        Directory.CreateDirectory(Path.Combine(_root, "App"));
        await using var services = new ServiceCollection()
            .AddSingleton(new ApplicationPaths(_root))
            .AddSingleton(new ApplicationEnvironment("local"))
            .AddSingleton<LaraNet.Core.Cache.ICacheStore>(new LaraNet.Core.Cache.ArrayStore())
            .AddPulse(o => { o.Enabled = true; o.ConnectionFactory = _ => new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"); })
            .BuildServiceProvider();
        Assert.Equal(0, await new Artisan(services, services.GetServices<CommandDescriptor>()).CallAsync("pulse:install"));
        Assert.True(File.Exists(Path.Combine(_root, "App", "Providers", "PulseServiceProvider.cs")));
        Assert.False(Directory.Exists(Path.Combine(_root, "app")));
    }

    // ----- review round: make:test, the project file first, linked folders -----

    [Fact]
    public async Task A_conditional_RootNamespace_in_Directory_Build_props_does_not_matter_when_the_project_sets_one()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"),
            "<Project><PropertyGroup Condition=\"'$(Configuration)' == 'Release'\"><RootNamespace>Props.Release</RootNamespace></PropertyGroup></Project>");
        Project();
        Assert.True(ApplicationNamespace.TryRoot(new ApplicationPaths(_root), out var root, out var error), error);
        Assert.Equal("Shop", root);
        Assert.Equal(0, (await Run("make:controller", "PhotoController")).Code);
        Assert.Contains("namespace Shop.App.Http.Controllers;", File.ReadAllText(Path.Combine(_root, "app/Http/Controllers/PhotoController.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_props_file_is_still_consulted_when_the_project_sets_no_RootNamespace_and_its_errors_count_then()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project><PropertyGroup><RootNamespace>Acme.Props</RootNamespace></PropertyGroup></Project>");
        Project("<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Assert.True(ApplicationNamespace.TryRoot(new ApplicationPaths(_root), out var root, out _));
        Assert.Equal("Acme.Props", root);

        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project><PropertyGroup Condition=\"x\"><RootNamespace>A</RootNamespace></PropertyGroup></Project>");
        Assert.False(ApplicationNamespace.TryRoot(new ApplicationPaths(_root), out _, out var error));
        Assert.Contains("Directory.Build.props", error, StringComparison.Ordinal);
    }

    private void TestProject(string folder = "Shop.Tests")
    {
        Directory.CreateDirectory(Path.Combine(_root, "tests", folder));
        File.WriteAllText(Path.Combine(_root, "tests", folder, folder + ".csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
    }

    [Fact]
    public async Task make_test_writes_into_the_applications_test_project_with_its_namespace()
    {
        Project();
        TestProject();
        Assert.Equal(0, (await Run("make:test", "Auth/LoginTest")).Code);
        Assert.Equal(0, (await Run("make:test", "MathTest", "--unit")).Code);
        Assert.Equal(Sorted("Shop.csproj", "tests/Shop.Tests/Shop.Tests.csproj", "tests/Shop.Tests/Feature/Auth/LoginTest.cs", "tests/Shop.Tests/Unit/MathTest.cs"), Files(_root));
        Assert.Contains("namespace Shop.Tests.Feature.Auth;", File.ReadAllText(Path.Combine(_root, "tests/Shop.Tests/Feature/Auth/LoginTest.cs")), StringComparison.Ordinal);
        Assert.Contains("namespace Shop.Tests.Unit;", File.ReadAllText(Path.Combine(_root, "tests/Shop.Tests/Unit/MathTest.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task make_test_feature_stub_uses_the_kits_helper_when_the_test_project_has_it_and_asserts_no_route_otherwise()
    {
        Project();
        TestProject();
        Assert.Equal(0, (await Run("make:test", "BareTest")).Code);
        var bare = File.ReadAllText(Path.Combine(_root, "tests/Shop.Tests/Feature/BareTest.cs"));
        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"^\s*(var response|response\.Assert)", System.Text.RegularExpressions.RegexOptions.Multiline), bare);
        Assert.DoesNotContain("StarterKitTestApp", bare, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(_root, "tests/Shop.Tests/TestCase.cs"), "namespace Shop.Tests;\npublic sealed class StarterKitTestApp { }\n");
        Assert.Equal(0, (await Run("make:test", "KitTest")).Code);
        var kit = File.ReadAllText(Path.Combine(_root, "tests/Shop.Tests/Feature/KitTest.cs"));
        Assert.Contains("StarterKitTestApp.CreateAsync()", kit, StringComparison.Ordinal);
        Assert.Contains("namespace Shop.Tests.Feature;", kit, StringComparison.Ordinal);

        // A unit test never boots the application.
        Assert.Equal(0, (await Run("make:test", "PlainTest", "--unit")).Code);
        Assert.DoesNotContain("StarterKitTestApp", File.ReadAllText(Path.Combine(_root, "tests/Shop.Tests/Unit/PlainTest.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task make_test_refuses_an_application_with_no_test_project_and_writes_nothing()
    {
        Project();
        var (code, output) = await Run("make:test", "PhotoTest");
        Assert.NotEqual(0, code);
        Assert.Contains("no test project", output, StringComparison.Ordinal);
        Assert.Equal(["Shop.csproj"], Files(_root));
    }

    [Fact]
    public async Task make_test_refuses_when_there_are_several_test_projects()
    {
        Project();
        TestProject("A.Tests");
        TestProject("B.Tests");
        var (code, output) = await Run("make:test", "PhotoTest");
        Assert.NotEqual(0, code);
        Assert.Contains("2 test projects", output, StringComparison.Ordinal);
        Assert.DoesNotContain("PhotoTest.cs", string.Join('\n', Files(_root)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task make_test_keeps_the_plain_layout_for_a_folder_with_no_project_file()
    {
        Assert.Equal(0, (await Run("make:test", "PhotoTest")).Code);
        Assert.Equal(["tests/Feature/PhotoTest.cs"], Files(_root));
    }

    [Fact]
    public async Task A_linked_folder_inside_the_application_cannot_lead_the_generator_outside()
    {
        Project();
        var outside = Directory.CreateTempSubdirectory("laranet-outside-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "app"));
            Directory.CreateSymbolicLink(Path.Combine(_root, "app", "Http"), outside);
            var (code, output) = await Run("make:controller", "PhotoController");
            Assert.NotEqual(0, code);
            Assert.Contains("outside the application folder", output, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public async Task A_linked_folder_that_stays_inside_the_application_is_fine()
    {
        Project();
        Directory.CreateDirectory(Path.Combine(_root, "app", "Shared"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "app", "Http"), Path.Combine(_root, "app", "Shared"));
        Assert.Equal(0, (await Run("make:controller", "PhotoController")).Code);
        Assert.True(File.Exists(Path.Combine(_root, "app", "Shared", "Controllers", "PhotoController.cs")));
    }
}
