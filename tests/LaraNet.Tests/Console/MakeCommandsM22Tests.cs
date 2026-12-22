using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: <c>make:*</c> writes C# that compiles, and <c>stub:publish</c> lets the application change it.</summary>
public sealed class MakeCommandsM22Tests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("laranet-m22-make-").FullName;
    private readonly ServiceProvider _services;
    private readonly Artisan _artisan;

    public MakeCommandsM22Tests()
    {
        File.WriteAllText(Path.Combine(_root, "Shop.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><RootNamespace>Shop</RootNamespace></PropertyGroup></Project>");
        // The test project the starter kits have: make:test writes into it.
        Directory.CreateDirectory(Path.Combine(_root, "tests", "Shop.Tests"));
        File.WriteAllText(Path.Combine(_root, "tests", "Shop.Tests", "Shop.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _services = new ServiceCollection().AddSingleton(new ApplicationPaths(_root)).BuildServiceProvider();
        _artisan = new Artisan(_services, MakeCommands.All());
    }

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<(int Code, string Output)> Run(params string[] args)
    {
        var output = ConsoleOutput.Buffered(width: 120);
        var code = await _artisan.RunAsync(args, output, TextReader.Null);
        return (code, output.Fetch());
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    [Fact]
    public async Task Every_generator_writes_a_class_that_compiles()
    {
        string[][] commands =
        [
            ["make:controller", "PhotoController"],
            ["make:controller", "Admin/PostController", "--resource"],
            ["make:controller", "Api/CommentController", "--api"],
            ["make:controller", "ShowDashboard", "-i"],
            ["make:request", "StorePostRequest"],
            ["make:job", "ProcessPodcast"],
            ["make:job", "SyncJob", "--sync"],
            ["make:mail", "OrderShipped"],
            ["make:notification", "InvoicePaid"],
            ["make:policy", "PostPolicy", "--model=Post"],
            ["make:policy", "GeneralPolicy"],
            ["make:test", "UserTest"],
            ["make:test", "Math/CalculatorTest", "--unit"],
        ];
        foreach (var command in commands)
            Assert.Equal(0, (await Run(command)).Code);

        Assert.Equal("\n   INFO  Controller [app/Http/Controllers/PhotoController.cs] created successfully.  \n\n", (await Run("make:controller", "PhotoController", "--force")).Output);
        Assert.Contains("namespace Shop.App.Http.Controllers.Admin;", Read("app/Http/Controllers/Admin/PostController.cs"), StringComparison.Ordinal);
        Assert.Contains("public sealed class PostPolicy : IResourcePolicy<User, Post>", Read("app/Policies/PostPolicy.cs"), StringComparison.Ordinal);
        Assert.Contains("namespace Shop.Tests.Unit.Math;", Read("tests/Shop.Tests/Unit/Math/CalculatorTest.cs"), StringComparison.Ordinal);

        // The generated files, with the models a policy names, compile against the framework.
        _ = typeof(LaraNet.Mail.Mailable);
        _ = typeof(LaraNet.Notifications.Notification);
        _ = typeof(LaraNet.Testing.TestApplication);
        _ = typeof(FactAttribute);
        var models = CSharpSyntaxTree.ParseText("namespace Shop.App.Models; public sealed class User { } public sealed class Post { }");
        // The stubs assume the SDK's ImplicitUsings, on in every new project.
        var implicitUsings = CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; " +
            "global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;");
        var trees = Directory.GetFiles(_root, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f)).Append(models).Append(implicitUsings).ToList();
        Assert.Equal(commands.Length + 2, trees.Count);
        var compilation = CSharpCompilation.Create("Shop", trees,
            AppDomain.CurrentDomain.GetAssemblies().Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).Select(static a => TestMetadataReferences.FromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var problems = compilation.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning).Select(static d => d.ToString()).ToList();
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task Existing_reserved_and_test_options_behave_as_in_Laravel()
    {
        Assert.Equal(0, (await Run("make:job", "ProcessPodcast", "--test")).Code);
        Assert.True(File.Exists(Path.Combine(_root, "app", "Jobs", "ProcessPodcast.cs")));
        Assert.True(File.Exists(Path.Combine(_root, "tests", "Shop.Tests", "Feature", "ProcessPodcastTest.cs")));

        var (code, output) = await Run("make:job", "ProcessPodcast");
        Assert.Equal(1, code);
        Assert.Equal("\n   ERROR  Job already exists.  \n\n", output);

        (code, output) = await Run("make:request", "class");
        Assert.Equal(1, code);
        Assert.Contains("The name \"class\" is reserved by C#.", output, StringComparison.Ordinal);

        (code, output) = await Run("make:mail", "Bad-Name");
        Assert.Equal(1, code);
        Assert.Contains("The name \"Bad-Name\" is not a valid C# class name.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Published_stubs_replace_the_frameworks()
    {
        var (code, output) = await Run("stub:publish");
        Assert.Equal(0, code);
        Assert.Equal("\n   INFO  Stubs published successfully.  \n\n", output);
        var stubs = Path.Combine(_root, "stubs");
        Assert.Equal(Stubs.All.Keys.Select(static k => k + ".stub").Order(StringComparer.Ordinal),
            Directory.GetFiles(stubs).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        File.WriteAllText(Path.Combine(stubs, "job.queued.stub"), "// custom\nnamespace {{ namespace }};\npublic sealed class {{ class }} { }\n");
        File.Delete(Path.Combine(stubs, "mail.stub"));
        Assert.Equal(0, (await Run("make:job", "Custom")).Code);
        Assert.Equal("// custom\nnamespace Shop.App.Jobs;\npublic sealed class Custom { }\n", Read("app/Jobs/Custom.cs"));

        // --existing rewrites only the published files; without --force nothing is overwritten.
        Assert.Equal(0, (await Run("stub:publish")).Code);
        Assert.StartsWith("// custom", File.ReadAllText(Path.Combine(stubs, "job.queued.stub")), StringComparison.Ordinal);
        File.Delete(Path.Combine(stubs, "mail.stub"));
        Assert.Equal(0, (await Run("stub:publish", "--existing")).Code);
        Assert.False(File.Exists(Path.Combine(stubs, "mail.stub")));
        Assert.Equal(Stubs.All["job.queued"], File.ReadAllText(Path.Combine(stubs, "job.queued.stub")));
    }
}
