using System.Text.RegularExpressions;
using LaraNet.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Core.Cli;

/// <summary>
/// The <c>make:*</c> generators and <c>stub:publish</c>, ported from Laravel's <c>GeneratorCommand</c>: each writes a C#
/// file from a stub, under the application's base path, in the namespace of its folder. A stub published to
/// <c>stubs/{name}.stub</c> (<c>stub:publish</c>) replaces the framework's.
/// </summary>
internal static partial class MakeCommands
{
    /// <summary>Every generator and <c>stub:publish</c>.</summary>
    public static IEnumerable<CommandDescriptor> All()
    {
        yield return Make("make:controller {name : The name of the controller} {--api : Exclude the create and edit methods from the controller} " +
            "{--i|invokable : Generate a single method, invokable controller class} {--r|resource : Generate a resource controller class} " +
            "{--f|force : Create the class even if the controller already exists} {--test : Generate an accompanying test for the controller}",
            "Create a new controller class", new Kind("Controller", "App/Http/Controllers", c =>
                c.Flag("invokable") ? "controller.invokable" : c.Flag("api") ? "controller.api" : c.Flag("resource") ? "controller" : "controller.plain"));
        yield return Make("make:request {name : The name of the request} {--f|force : Create the class even if the request already exists}",
            "Create a new form request class", new Kind("Request", "App/Http/Requests", static _ => "request"));
        yield return Make("make:job {name : The name of the job} {--f|force : Create the class even if the job already exists} " +
            "{--sync : Indicates that the job should be synchronous} {--test : Generate an accompanying test for the job}",
            "Create a new job class", new Kind("Job", "App/Jobs", static c => c.Flag("sync") ? "job" : "job.queued"));
        yield return Make("make:mail {name : The name of the mailable} {--f|force : Create the class even if the mailable already exists} " +
            "{--test : Generate an accompanying test for the mailable}",
            "Create a new email class", new Kind("Mailable", "App/Mail", static _ => "mail"));
        yield return Make("make:notification {name : The name of the notification} {--f|force : Create the class even if the notification already exists} " +
            "{--test : Generate an accompanying test for the notification}",
            "Create a new notification class", new Kind("Notification", "App/Notifications", static _ => "notification"));
        yield return Make("make:policy {name : The name of the policy} {--f|force : Create the class even if the policy already exists} " +
            "{--m|model= : The model that the policy applies to}",
            "Create a new policy class", new Kind("Policy", "App/Policies", static c => c.Option("model") is { Length: > 0 } ? "policy" : "policy.plain"));
        yield return Make("make:test {name : The name of the test} {--f|force : Create the test even if the test already exists} " +
            "{--u|unit : Create a unit test}",
            "Create a new test class", new Kind("Test", "Tests/Feature", static c => c.Flag("unit") ? "test.unit" : "test"));
        yield return CommandDescriptor.Parse(
            "stub:publish {--existing : Publish and overwrite only the files that have already been published} {--force : Overwrite any existing files}",
            static _ => new StubPublishCommand(), "Publish all stubs that are available for customization");
    }

    private sealed record Kind(string Type, string Folder, Func<Command, string> Stub);

    private static CommandDescriptor Make(string signature, string description, Kind kind)
        => CommandDescriptor.Parse(signature, _ => new GeneratorCommand(kind), description);

    // C# keywords (Laravel's reservedNames are PHP's).
    internal static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal",
        "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null",
        "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte",
        "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    /// <summary>
    /// The application's root namespace: <c>&lt;RootNamespace&gt;</c> of the project file in the base path, else the project
    /// file's name, else the base folder's name.
    /// </summary>
    public static string RootNamespace(ApplicationPaths paths) => ApplicationNamespace.Root(paths);

    private static string? StubPath(ApplicationPaths paths, string stub)
    {
        var custom = Path.Combine(paths.BasePath, "stubs", stub + ".stub");
        return File.Exists(custom) ? custom : null;
    }

    /// <summary>The stub's text: the published one when it exists, else the framework's.</summary>
    public static string Stub(ApplicationPaths paths, string name)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return StubPath(paths, name) is { } custom ? File.ReadAllText(custom) : Stubs.All[name];
    }

    private sealed class GeneratorCommand(Kind kind) : Command
    {
        public override async Task<int> HandleAsync()
        {
            var rawName = Argument("name")!.Trim().Replace('\\', '/');
            // A rooted name ("/etc/X", "C:\X") would otherwise lose its leading slash below and land inside the folder.
            if (rawName.StartsWith('/') || Path.IsPathRooted(rawName))
            {
                Components.Error($"The name \"{Argument("name")}\" is not a valid C# class name.");
                return Failure;
            }
            var input = rawName.Trim('/');
            if (input.EndsWith(".cs", StringComparison.Ordinal))
                input = input[..^3];
            var segments = input.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var className = segments.Length == 0 ? "" : segments[^1];
            if (Reserved.Contains(className.ToLowerInvariant()))
            {
                Components.Error($"The name \"{Argument("name")}\" is reserved by C#.");
                return Failure;
            }
            // Laravel writes any name; a C# file needs identifiers for its namespace and class.
            if (segments.Length == 0 || segments.Any(static s => !Identifier().IsMatch(s)))
            {
                Components.Error($"The name \"{Argument("name")}\" is not a valid C# class name.");
                return Failure;
            }
            var paths = Services.GetService<ApplicationPaths>() ?? new ApplicationPaths();
            // make:test --unit writes under Tests/Unit (Laravel's tests/Unit).
            var baseFolder = kind.Type == "Test" && Flag("unit") ? "Tests/Unit" : kind.Folder;
            var folder = baseFolder + (segments.Length > 1 ? "/" + string.Join('/', segments[..^1]) : "");
            // The files go where the application keeps its code (app/ or App/); the namespace keeps the Laravel-style segments.
            var relative = ApplicationFolders.ResolvePath(paths, folder) + "/" + className + ".cs";
            string? namespaceRoot = null;
            string? stubName = null;
            if (kind.Type == "Test")
            {
                // A test belongs in the application's test project (tests/MyApp.Tests/Feature/...), whose own namespace it uses.
                switch (TestProjects.Find(paths, out var testProject, out var testProblem))
                {
                    case TestProjects.Result.Found:
                        var testFolder = (Flag("unit") ? "Unit" : "Feature") + (segments.Length > 1 ? "/" + string.Join('/', segments[..^1]) : "");
                        relative = Path.GetRelativePath(paths.BasePath, testProject!.Directory).Replace('\\', '/') + "/" + testFolder + "/" + className + ".cs";
                        namespaceRoot = testProject.Namespace;
                        if (!Flag("unit") && TestProjects.HasStarterKitHelper(testProject.Directory))
                            stubName = "test.kit";
                        folder = testFolder;
                        break;
                    case TestProjects.Result.Refused:
                        Components.Error(testProblem!);
                        return Failure;
                }
            }
            var path = ApplicationFolders.Combine(paths, relative);
            if (path is null)
            {
                Components.Error($"The name \"{Argument("name")}\" would write outside the application folder.");
                return Failure;
            }
            if (File.Exists(path) && !Flag("force"))
            {
                Components.Error($"{kind.Type} already exists.");
                return Failure;
            }
            if (!ApplicationNamespace.TryRoot(paths, out var root, out var namespaceError))
            {
                Components.Error(namespaceError);
                return Failure;
            }
            var ns = (namespaceRoot ?? root) + "." + folder.Replace('/', '.');
            var stub = Stub(paths, stubName ?? kind.Stub(this));
            var model = HasOption("model") ? Option("model") : null;
            // The model goes into the generated C#: a type name, optionally namespace-qualified (App.Models.Post).
            if (model is { Length: > 0 } && model.Split('.').Any(static p => !Identifier().IsMatch(p) || Reserved.Contains(p.ToLowerInvariant())))
            {
                Components.Error($"The model \"{model}\" is not a valid C# type name.");
                return Failure;
            }
            var modelName = model is { Length: > 0 } ? model[(model.LastIndexOf('.') + 1)..] : "";
            var text = stub
                .Replace("{{ rootNamespace }}", root, StringComparison.Ordinal)
                .Replace("{{ namespace }}", ns, StringComparison.Ordinal)
                .Replace("{{ class }}", className, StringComparison.Ordinal)
                .Replace("{{ model }}", model ?? "", StringComparison.Ordinal)
                .Replace("{{ modelVariable }}", modelName.Length > 0 ? char.ToLowerInvariant(modelName[0]) + modelName[1..] : "", StringComparison.Ordinal);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text, CancellationToken).ConfigureAwait(false);
            Components.Info($"{kind.Type} [{relative}] created successfully.");
            if (HasOption("test") && Flag("test"))
            {
                var testName = string.Join('/', segments) + "Test";
                await CallAsync("make:test", [new("name", testName), new("--force", Flag("force"))]).ConfigureAwait(false);
            }
            return Success;
        }
    }

    private sealed class StubPublishCommand : Command
    {
        public override async Task<int> HandleAsync()
        {
            var paths = Services.GetService<ApplicationPaths>() ?? new ApplicationPaths();
            var directory = Path.Combine(paths.BasePath, "stubs");
            Directory.CreateDirectory(directory);
            foreach (var (name, text) in Stubs.All.OrderBy(static s => s.Key, StringComparer.Ordinal))
            {
                var target = Path.Combine(directory, name + ".stub");
                var exists = File.Exists(target);
                if ((Flag("existing") && exists) || (!Flag("existing") && (Flag("force") || !exists)))
                    await File.WriteAllTextAsync(target, text, CancellationToken).ConfigureAwait(false);
            }
            Components.Info("Stubs published successfully.");
            return Success;
        }
    }
}

/// <summary>The framework's stubs for <c>make:*</c>, by name.</summary>
internal static class Stubs
{
    /// <summary>Every stub.</summary>
    public static IReadOnlyDictionary<string, string> All { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["controller.plain"] = """
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
            }

            """,
        ["controller"] = """
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
                /// <summary>Display a listing of the resource.</summary>
                public Response Index() => Response.Empty();

                /// <summary>Show the form for creating a new resource.</summary>
                public Response Create() => Response.Empty();

                /// <summary>Store a newly created resource in storage.</summary>
                public Response Store() => Response.Empty();

                /// <summary>Display the specified resource.</summary>
                public Response Show(string id) => Response.Empty();

                /// <summary>Show the form for editing the specified resource.</summary>
                public Response Edit(string id) => Response.Empty();

                /// <summary>Update the specified resource in storage.</summary>
                public Response Update(string id) => Response.Empty();

                /// <summary>Remove the specified resource from storage.</summary>
                public Response Destroy(string id) => Response.Empty();
            }

            """,
        ["controller.api"] = """
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
                /// <summary>Display a listing of the resource.</summary>
                public Response Index() => Response.Empty();

                /// <summary>Store a newly created resource in storage.</summary>
                public Response Store() => Response.Empty();

                /// <summary>Display the specified resource.</summary>
                public Response Show(string id) => Response.Empty();

                /// <summary>Update the specified resource in storage.</summary>
                public Response Update(string id) => Response.Empty();

                /// <summary>Remove the specified resource from storage.</summary>
                public Response Destroy(string id) => Response.Empty();
            }

            """,
        ["controller.invokable"] = """
            using LaraNet.Core.Http;
            using LaraNet.Core.Routing;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
                /// <summary>Handle the incoming request.</summary>
                public Response Invoke() => Response.Empty();
            }

            """,
        ["request"] = """
            using LaraNet.Core.Http;
            using LaraNet.Core.Validation;

            namespace {{ namespace }};

            public sealed record {{ class }} : IFormRequest
            {
                /// <summary>The validation rules that apply to the request.</summary>
                public RuleSet Rules() => new()
                {
                };
            }

            """,
        ["job"] = """
            using LaraNet.Core.Queue;

            namespace {{ namespace }};

            public sealed class {{ class }} : Job
            {
                /// <summary>Execute the job.</summary>
                public Task Handle(CancellationToken ct) => Task.CompletedTask;
            }

            """,
        ["job.queued"] = """
            using LaraNet.Core.Queue;

            namespace {{ namespace }};

            public sealed class {{ class }} : Job, IShouldQueue
            {
                /// <summary>Execute the job.</summary>
                public Task Handle(CancellationToken ct) => Task.CompletedTask;
            }

            """,
        ["mail"] = """
            using LaraNet.Mail;

            namespace {{ namespace }};

            public sealed class {{ class }} : Mailable
            {
                /// <summary>Get the message envelope.</summary>
                public override Envelope? Envelope() => new() { Subject = "{{ class }}" };

                /// <summary>Get the message content definition.</summary>
                public override Content? Content() => new() { HtmlString = "<p>{{ class }}</p>" };

                /// <summary>Get the attachments for the message.</summary>
                public override IEnumerable<Attachment> Attachments() => [];
            }

            """,
        ["notification"] = """
            using LaraNet.Mail;
            using LaraNet.Notifications;

            namespace {{ namespace }};

            public sealed class {{ class }} : Notification, IMailNotification
            {
                /// <summary>Get the notification's delivery channels.</summary>
                public override IReadOnlyList<string> Via(INotifiable notifiable) => [NotificationChannels.Mail];

                /// <summary>Get the mail representation of the notification.</summary>
                public MailMessage ToMail(INotifiable notifiable) => new MailMessage()
                    .Line("The introduction to the notification.")
                    .Action("Notification Action", "/")
                    .Line("Thank you for using our application!");
            }

            """,
        ["policy.plain"] = """
            using LaraNet.Core.Auth;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
            }

            """,
        ["policy"] = """
            using LaraNet.Core.Auth;
            using {{ rootNamespace }}.App.Models;

            namespace {{ namespace }};

            public sealed class {{ class }} : IResourcePolicy<User, {{ model }}>
            {
                /// <summary>Determine whether the user may perform <paramref name="ability"/> on the {{ modelVariable }}.</summary>
                public PolicyResult Authorize(User user, {{ model }} {{ modelVariable }}, string ability)
                    => PolicyResult.Deny("This action is unauthorized.");
            }

            """,
        ["test"] = """
            using LaraNet.Core.Hosting;
            using LaraNet.Testing;
            using Xunit;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
                /// <summary>A basic feature test example.</summary>
                [Fact]
                public async Task Test_example()
                {
                    // Configure the application under test as Program.cs does: its services and routes.
                    await using var app = TestApplication.Create(Application.Configure());

                    // Then request a route the application defines and assert on the response, for example:
                    //   var response = await app.GetAsync("/");
                    //   response.AssertStatus(200);
                    Assert.NotNull(app);
                }
            }

            """,
        // For a test project that has the starter kit's helper, which boots the whole application as the kit's own tests do.
        ["test.kit"] = """
            using Xunit;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
                /// <summary>A basic feature test example.</summary>
                [Fact]
                public async Task Test_example()
                {
                    await using var env = await StarterKitTestApp.CreateAsync();

                    var response = await env.App.GetAsync("/");

                    response.AssertOk();
                }
            }

            """,
        ["test.unit"] = """
            using Xunit;

            namespace {{ namespace }};

            public sealed class {{ class }}
            {
                /// <summary>A basic unit test example.</summary>
                [Fact]
                public void Test_example()
                {
                    Assert.True(true);
                }
            }

            """,
    };
}
