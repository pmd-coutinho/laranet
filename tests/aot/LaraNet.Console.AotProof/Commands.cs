using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;

namespace ConsoleProof;

/// <summary>Formats greetings; the generated factory injects it.</summary>
public sealed class Greeter
{
    public string Greet(string name) => "Hello, " + name + "!";
}

/// <summary>A generated command: the generator parses the signature and registers a factory, with no reflection.</summary>
[Signature("greet {name : Who to greet} {others?* : More names} {--shout : Use capitals} {--times=1 : How often}", Description = "Greet someone")]
public sealed class GreetCommand(Greeter greeter) : Command
{
    public override Task<int> HandleAsync()
    {
        var names = new List<string> { Argument("name")! };
        names.AddRange(ArgumentValues("others"));
        var times = int.Parse(Option("times")!, System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < times; i++)
        {
            foreach (var name in names)
            {
                var text = greeter.Greet(name);
                Line(Flag("shout") ? text.ToUpperInvariant() : text);
            }
        }
        return Task.FromResult(Success);
    }
}

/// <summary>A configuration file the generator registers.</summary>
public sealed class ServicesConfig : IConfigFile
{
    public static string Name => "services";

    public static ConfigTree Define() => new()
    {
        ["billing"] = new ConfigTree { ["key"] = Env.Get("BILLING_KEY", "none"), ["retries"] = 3, ["regions"] = new List<object?> { "eu", "us" } },
    };
}
