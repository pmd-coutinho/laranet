using ConsoleProof;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;

// M22 Native AOT proof: the console, configuration cache and scheduler work in a native binary. Every check throws on
// a mismatch. With arguments, this binary is the application: Main hands them to app.RunAsync(args), the entry point an
// application ships (`./ConsoleProof greet Taylor`). Without, it is the proof: it runs itself with argv, then checks the
// console in-process.
const string RootVariable = "LARANET_CONSOLE_PROOF_ROOT";
var ticks = 0;

if (args.Length > 0)
{
    var entryRoot = Environment.GetEnvironmentVariable(RootVariable) ?? throw new InvalidOperationException(RootVariable + " is not set.");
    await using var entry = Build(entryRoot, store: null, args);
    await entry.RunAsync(args);
    return Environment.ExitCode;
}

var root = Path.Combine(Path.GetTempPath(), "laranet-aot-m22-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
File.WriteAllText(Path.Combine(root, ".env"), "APP_NAME=\"Console Proof\"\nAPP_ENV=local\nBILLING_KEY=from-dotenv\n");

void Check(bool condition, string what)
{
    if (!condition)
        throw new Exception("AOT console proof failed: " + what);
    Console.WriteLine("ok   " + what);
}

Application Build(string basePath, IEnvironmentStore? store, string[] arguments)
{
    var builder = Application.Configure().WithBasePath(basePath).WithEnvironmentFile();
    if (store is not null)
        builder = builder.WithEnvironmentStore(store);
    return builder
        .WithServices(static s => s.AddSingleton<Greeter>())
        .WithRoutes(static routes => routes.Map(static r => r.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("ok")))))
        .WithCommand("tick", _ =>
        {
            Interlocked.Increment(ref ticks);
            return Task.FromResult(0);
        }, "Count a tick")
        .WithSchedule(static schedule =>
        {
            schedule.Command("tick").EveryMinute().Describe("Count ticks");
            schedule.Call(static () => { }).Name("nightly").DailyAt("02:30").InTimezone("UTC");
        })
        .Build(arguments);
}

Application BuildInProcess(IEnvironmentStore store) => Build(root, store, []);

// Runs this binary with argv, as a user runs the application's own commands.
async Task<(int Code, string Output, string Errors)> Exec(params string[] arguments)
{
    var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
        UseShellExecute = false,
    };
    foreach (var argument in arguments)
        start.ArgumentList.Add(argument);
    start.Environment[RootVariable] = root;
    start.Environment["NO_COLOR"] = "1";
    using var process = System.Diagnostics.Process.Start(start)!;
    process.StandardInput.Close();
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    return (process.ExitCode, await output, await errors);
}

async Task<(int Code, string Output)> Run(Application app, params string[] args)
{
    var output = ConsoleOutput.Buffered(width: 120);
    var code = await app.Artisan.RunAsync(args, output, TextReader.Null);
    return (code, output.Fetch());
}

try
{
    // The argv entry point: Main -> app.RunAsync(args) -> the console.
    {
        var (code, output, errors) = await Exec("list");
        Check(code == 0 && output.Contains(" greet ", StringComparison.Ordinal) && output.Contains(" schedule:run ", StringComparison.Ordinal),
            "argv: list");
        (code, output, errors) = await Exec("greet", "Taylor", "--shout");
        Check(code == 0 && output == "HELLO, TAYLOR!\n", "argv: a generated command with an argument and an option");
        (code, output, errors) = await Exec("greet");
        Check(code == 1 && errors.Contains("Not enough arguments (missing: \"name\").", StringComparison.Ordinal), "argv: a missing argument exits 1");
        (code, output, errors) = await Exec("schedule:run");
        Check(code == 0 && output.Contains("Running [artisan tick]", StringComparison.Ordinal), "argv: schedule:run runs the due command");
        (code, output, errors) = await Exec("frobnicate");
        Check(code == 1 && errors.Contains("Command \"frobnicate\" is not defined.", StringComparison.Ordinal), "argv: an unknown command exits 1");
        (code, output, errors) = await Exec("no:such-command");
        Check(code == 1 && errors.Contains("There are no commands defined in the \"no\" namespace.", StringComparison.Ordinal), "argv: an unknown namespace exits 1");
    }

    await using (var app = BuildInProcess(new InMemoryEnvironmentStore()))
    {
        var (code, output) = await Run(app, "list");
        Check(code == 0 && output.Contains(" greet ", StringComparison.Ordinal) && output.Contains("Greet someone", StringComparison.Ordinal)
            && output.Contains(" schedule:run ", StringComparison.Ordinal) && output.Contains(" config:cache ", StringComparison.Ordinal), "list shows the generated and built-in commands");

        (code, output) = await Run(app, "greet", "Taylor", "Abigail", "--times=2", "--shout");
        Check(code == 0 && output == "HELLO, TAYLOR!\nHELLO, ABIGAIL!\nHELLO, TAYLOR!\nHELLO, ABIGAIL!\n", "a generated command with arguments and options");

        (code, output) = await Run(app, "greet");
        Check(code == 1 && output.Contains("Not enough arguments (missing: \"name\").", StringComparison.Ordinal), "a missing argument is reported");

        (code, output) = await Run(app, "help", "greet");
        Check(code == 0 && output.Contains("greet [options] [--] <name> [<others>...]", StringComparison.Ordinal), "help shows the generated signature");

        Check(app.Services.GetRequiredService<ConfigRepository>().String("services.billing.key") == "from-dotenv", ".env feeds a generated config file");

        (code, output) = await Run(app, "config:cache");
        Check(code == 0 && output.Contains("Configuration cached successfully.", StringComparison.Ordinal), "config:cache");

        (code, output) = await Run(app, "schedule:list");
        Check(code == 0 && output.Contains("  *  * * * *  artisan tick ...", StringComparison.Ordinal)
            && output.Contains("  30 2 * * *  nightly ...", StringComparison.Ordinal), "schedule:list");

        (code, output) = await Run(app, "schedule:list", "-v");
        Check(code == 0 && output.Contains("⇁ Count ticks", StringComparison.Ordinal), "schedule:list -v shows descriptions");

        (code, output) = await Run(app, "schedule:list", "--json");
        Check(code == 0 && output.Contains("\"expression\":\"* * * * *\"", StringComparison.Ordinal), "schedule:list --json");

        (code, output) = await Run(app, "schedule:run");
        Check(code == 0 && ticks == 1 && output.Contains("Running [artisan tick]", StringComparison.Ordinal), "a schedule:run tick runs the due command");

        (code, output) = await Run(app, "about", "--json");
        Check(code == 0 && output.Contains("\"application_name\":\"Console Proof\"", StringComparison.Ordinal), "about --json");

        (code, output) = await Run(app, "route:list", "--json");
        Check(code == 0 && output.Contains("\"uri\":\"health\"", StringComparison.Ordinal) && output.Contains("\"method\":\"GET|HEAD\"", StringComparison.Ordinal), "route:list --json");
    }

    // The cache wins over .env, which is not read at all.
    File.WriteAllText(Path.Combine(root, ".env"), "BILLING_KEY=changed\n");
    var store = new InMemoryEnvironmentStore();
    await using (var app = BuildInProcess(store))
    {
        var config = app.Services.GetRequiredService<ConfigRepository>();
        Check(config.LoadedFromCache && config.String("services.billing.key") == "from-dotenv" && config.Integer("services.billing.retries") == 3
            && config.List("services.billing.regions").Count == 2 && config.String("app.name") == "Console Proof", "a read from the configuration cache");
        Check(store.Get("BILLING_KEY") is null, "env() sees no .env values once the configuration is cached");
        var (code, _) = await Run(app, "config:clear");
        Check(code == 0 && !File.Exists(Path.Combine(root, "bootstrap", "cache", "config.json")), "config:clear");
    }
    await using (var app = BuildInProcess(new InMemoryEnvironmentStore()))
        Check(app.Services.GetRequiredService<ConfigRepository>().String("services.billing.key") == "changed", ".env is read again after config:clear");
}
finally
{
    Directory.Delete(root, recursive: true);
}

Console.WriteLine("AOT console proof passed.");
return 0;
