using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Cli;
using LaraNet.Core.Configuration;
using LaraNet.Core.Configuration.DotEnv;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>
/// M22: phpdotenv, env(), the config repository, signatures and their input, and the console output helpers (tables,
/// progress bars, writers, components, questions) against what Laravel 12 recorded.
/// </summary>
public sealed class ConsoleConformanceM22Tests
{
    private static JsonNode Laravel => M22Recording.Laravel;

    /// <summary>A LaraNet value (config tree, list, long, double, bool, string, null) as JSON, to compare with the recording.</summary>
    internal static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        IDictionary<string, object?> tree => new JsonObject(tree.Select(static p => KeyValuePair.Create(p.Key, ToNode(p.Value)))),
        IReadOnlyDictionary<string, object?> tree => new JsonObject(tree.Select(static p => KeyValuePair.Create(p.Key, ToNode(p.Value)))),
        IEnumerable<KeyValuePair<string, string?>> pairs => new JsonObject(pairs.Select(static p => KeyValuePair.Create(p.Key, ToNode(p.Value)))),
        System.Collections.IEnumerable list => new JsonArray(list.Cast<object?>().Select(ToNode).ToArray()),
        _ => JsonValue.Create(value.ToString()),
    };

    private static void Same(JsonNode? expected, object? actual, string label)
    {
        var node = ToNode(actual);
        Assert.True(JsonNode.DeepEquals(expected, node), $"{label}: expected {expected?.ToJsonString() ?? "null"}, got {node?.ToJsonString() ?? "null"}");
    }

    // ----- dotenv and env() -----

    [Fact]
    public void Env_write_variables_edits_the_file_as_Laravel_does()
    {
        var directory = Directory.CreateTempSubdirectory("laranet-m22-envwrite-").FullName;
        try
        {
            var failures = new StringBuilder();
            foreach (var c in Laravel["env_write"]!.AsArray())
            {
                var name = (string)c!["name"]!;
                var path = Path.Combine(directory, "case.env");
                File.Delete(path);
                if ((string?)c["initial"] is { } initial)
                    File.WriteAllText(path, initial);
                var variables = c["variables"]!.AsObject().Select(static p => KeyValuePair.Create(p.Key, (string)p.Value!)).ToList();
                string? result = null;
                string? error = null;
                try
                {
                    if (variables.Count == 1)
                        Env.WriteVariable(variables[0].Key, variables[0].Value, path, (bool)c["overwrite"]!);
                    else
                        Env.WriteVariables(variables, path, (bool)c["overwrite"]!);
                    result = File.ReadAllText(path);
                }
                catch (InvalidOperationException e)
                {
                    error = e.Message.Replace(path, "{path}", StringComparison.Ordinal);
                }
                if (result != (string?)c["result"] || error != (string?)c["error"])
                    failures.AppendLine($"{name}: expected {c["result"]?.ToJsonString() ?? c["error"]?.ToJsonString()}, got {(result is null ? error : JsonValue.Create(result).ToJsonString())}");
            }
            Assert.True(failures.Length == 0, failures.ToString());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }


    [Fact]
    public void Dotenv_files_load_as_phpdotenv_loads_them()
    {
        var failures = new StringBuilder();
        foreach (var c in Laravel["dotenv"]!.AsArray())
        {
            var name = (string)c!["name"]!;
            var store = new InMemoryEnvironmentStore(c["externals"]!.AsObject().Select(static p => KeyValuePair.Create(p.Key, (string)p.Value!)));
            IReadOnlyDictionary<string, string?> loaded;
            try
            {
                loaded = new DotEnvLoader(store).Load(DotEnvParser.Parse((string)c["content"]!));
            }
            catch (DotEnvParseException e)
            {
                var expected = (string?)c["error"];
                if (expected is null || !expected.EndsWith(": " + e.Message, StringComparison.Ordinal))
                    failures.AppendLine($"{name}: expected {expected ?? "no error"}, got {e.Message}");
                continue;
            }
            if (c["error"] is { } error)
            {
                failures.AppendLine($"{name}: expected {error}, loaded fine");
                continue;
            }
            if (!JsonNode.DeepEquals(c["loaded"], ToNode(loaded)))
                failures.AppendLine($"{name}: loaded {ToNode(loaded)!.ToJsonString()}, expected {c["loaded"]!.ToJsonString()}");
            using var _ = Env.UseStore(store);
            foreach (var (key, read) in c["reads"]!.AsObject())
            {
                var raw = store.Get(key);
                if (raw != (string?)read!["raw"])
                    failures.AppendLine($"{name}.{key}: raw {raw}, expected {read["raw"]}");
                var value = Env.Get(key, "__default__");
                if (!JsonNode.DeepEquals(read["value"], ToNode(value)) || ConfigRepository.PhpType(value) != (string)read["type"]!)
                    failures.AppendLine($"{name}.{key}: env() {ToNode(value)?.ToJsonString()} ({ConfigRepository.PhpType(value)}), expected {read["value"]?.ToJsonString()} ({read["type"]})");
            }
        }
        Assert.True(failures.Length == 0, failures.ToString());
    }

    [Fact]
    public void Env_converts_values_as_Laravel_does()
    {
        var conversions = Laravel["env_conversions"]!;
        foreach (var c in conversions["cases"]!.AsArray())
        {
            var value = Env.Convert((string)c!["raw"]!);
            Same(c["value"], value, (string)c["raw"]!);
            Assert.Equal((string)c["type"]!, ConfigRepository.PhpType(value));
        }
        using var _ = Env.UseStore(new InMemoryEnvironmentStore());
        Assert.Equal((string)conversions["missing_with_default"]!, Env.Get("LARANET_M22_MISSING", "fallback"));
        Assert.Equal((string)conversions["get_or_fail_message"]!, Assert.Throws<InvalidOperationException>(() => Env.GetOrFail("LARANET_M22_MISSING")).Message);
    }

    // ----- config -----

    [Fact]
    public void Config_repository_matches_Laravels()
    {
        var config = new ConfigRepository(new Dictionary<string, object?>
        {
            ["app"] = new ConfigTree
            {
                ["name"] = "Laravel", ["debug"] = false, ["port"] = 8080L, ["ratio"] = 0.5, ["providers"] = new List<object?> { "A", "B" },
                ["nested"] = new ConfigTree { ["deep"] = new ConfigTree { ["value"] = "x" } }, ["empty"] = null,
            },
            ["cache"] = new ConfigTree { ["default"] = "file" },
            ["dotted.key"] = "literal",
        });
        var operations = new Dictionary<string, Func<object?>>(StringComparer.Ordinal)
        {
            ["get app.name"] = () => config.Get("app.name"),
            ["get app.nested.deep.value"] = () => config.Get("app.nested.deep.value"),
            ["get app.nested"] = () => config.Get("app.nested"),
            ["get app.missing default"] = () => config.Get("app.missing", "fallback"),
            ["get app.empty default"] = () => config.Get("app.empty", "fallback"),
            ["get app.name.deeper"] = () => config.Get("app.name.deeper", "fallback"),
            ["get dotted.key"] = () => config.Get("dotted.key"),
            ["get app.providers.1"] = () => config.Get("app.providers.1"),
            ["has app.name"] = () => config.Has("app.name"),
            ["has app.empty"] = () => config.Has("app.empty"),
            ["has app.missing"] = () => config.Has("app.missing"),
            ["getMany"] = () => config.GetMany([new("app.name", null), new("app.missing", "dflt")]),
            ["string app.name"] = () => config.String("app.name"),
            ["string app.port"] = () => config.String("app.port"),
            ["integer app.port"] = () => config.Integer("app.port"),
            ["integer app.name"] = () => config.Integer("app.name"),
            ["float app.ratio"] = () => config.Float("app.ratio"),
            ["float app.port"] = () => config.Float("app.port"),
            ["boolean app.debug"] = () => config.Boolean("app.debug"),
            ["boolean app.port"] = () => config.Boolean("app.port"),
            ["array app.providers"] = () => config.Array("app.providers"),
            ["array app.name"] = () => config.Array("app.name"),
            ["string missing default"] = () => config.String("app.missing", "d"),
            ["integer null"] = () => config.Integer("app.empty"),
            ["set app.name"] = () => { config.Set("app.name", "Renamed"); return config.Get("app.name"); },
            ["set new.deep.key"] = () => { config.Set("new.deep.key", 1L); return config.Get("new"); },
            ["set over scalar"] = () => { config.Set("app.name.sub", "x"); return config.Get("app.name"); },
            ["set many"] = () => { config.Set([new("a.b", 1L), new("c", 2L)]); return new List<object?> { config.Get("a"), config.Get("c") }; },
            ["prepend"] = () => { config.Prepend("app.providers", "Z"); return config.Get("app.providers"); },
            ["push"] = () => { config.Push("app.providers", "Y"); return config.Get("app.providers"); },
            ["push missing"] = () => { config.Push("fresh.list", "one"); return config.Get("fresh.list"); },
            ["all"] = () => config.All(),
        };
        foreach (var op in Laravel["config"]!.AsArray())
        {
            var name = (string)op!["op"]!;
            if (op["error"] is { } error)
                Assert.Equal((string)error!, Assert.Throws<ArgumentException>(() => operations[name]()).Message);
            else
                Same(op["value"], operations[name](), name);
        }
    }

    // ----- signatures -----

    [Fact]
    public void Signatures_parse_as_Laravels_parser_does()
    {
        foreach (var c in Laravel["signatures"]!["parse"]!.AsArray())
        {
            var text = (string)c!["signature"]!;
            if (c["error"] is { } error)
            {
                Assert.Equal((string)error!, Assert.Throws<SignatureException>(() => SignatureParser.Parse(text)).Message);
                continue;
            }
            var signature = SignatureParser.Parse(text);
            Assert.Equal((string)c["name"]!, signature.Name);
            var arguments = new JsonArray(signature.Arguments.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name,
                ["required"] = a.Required,
                ["array"] = a.IsArray,
                ["default"] = a.IsArray ? (a.Defaults is not null ? ToNode(a.Defaults) : a.Required ? null : new JsonArray()) : ToNode(a.Default),
                ["description"] = a.Description,
            }).ToArray());
            var options = new JsonArray(signature.Options.Select(o => (JsonNode)new JsonObject
            {
                ["name"] = o.Name,
                ["shortcut"] = o.Shortcut,
                ["accepts_value"] = o.AcceptsValue,
                ["value_required"] = o.ValueRequired,
                ["value_optional"] = o.AcceptsValue && !o.ValueRequired,
                ["array"] = o.IsArray,
                ["default"] = !o.AcceptsValue ? false : o.IsArray ? ToNode(o.Defaults ?? (IReadOnlyList<string>)[]) : ToNode(o.Default),
                ["description"] = o.Description,
            }).ToArray());
            Assert.True(JsonNode.DeepEquals(c["arguments"], arguments), $"{text}: arguments {arguments.ToJsonString()}, expected {c["arguments"]!.ToJsonString()}");
            Assert.True(JsonNode.DeepEquals(c["options"], options), $"{text}: options {options.ToJsonString()}, expected {c["options"]!.ToJsonString()}");
        }
    }

    [Fact]
    public void Input_parses_as_Symfonys_ArgvInput_does()
    {
        foreach (var c in Laravel["signatures"]!["input"]!.AsArray())
        {
            var signature = SignatureParser.Parse((string)c!["signature"]!);
            var argv = c["argv"]!.AsArray().Select(static a => (string)a!).ToList();
            var label = c["signature"] + " " + string.Join(' ', argv);
            if (c["error"] is { } error)
            {
                Assert.Equal((string)error!, Assert.Throws<CommandInputException>(() => CommandInput.Parse(new CommandDefinition(signature), argv, signature.Name)).Message);
                continue;
            }
            var input = CommandInput.Parse(new CommandDefinition(signature), argv, signature.Name);
            Same(c["arguments"], input.Arguments(), label + " arguments");
            var options = signature.Options.ToDictionary(static o => o.Name, o => input.Option(o.Name), StringComparer.Ordinal);
            Same(c["options"], options, label + " options");
        }
    }

    // ----- output -----

    private static object? Cell(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => (string?)node,
    };

    [Fact]
    public void Tables_render_as_Symfony_renders_them()
    {
        foreach (var t in Laravel["output"]!["tables"]!.AsArray())
        {
            var output = ConsoleOutput.Buffered();
            var headers = t!["headers"]!.AsArray().Select(static h => (string)h!).ToList();
            var rows = t["rows"]!.AsArray().Select(static r => (IReadOnlyList<object?>)r!.AsArray().Select(Cell).ToList()).ToList();
            TableRenderer.Render(output, headers, rows, TableStyle.Named((string)t["style"]!));
            Assert.Equal((string)t["output"]!, output.Fetch());
        }
    }

    [Fact]
    public void Progress_bars_draw_as_Symfony_draws_them()
    {
        foreach (var p in Laravel["output"]!["progress"]!.AsArray())
        {
            var name = (string)p!["name"]!;
            if (name == "with_progress_bar_iterable")
                continue;
            var output = ConsoleOutput.Buffered();
            var clock = new SteppedClock();
            var max = (int)p["max"]!;
            var bar = new ProgressBar(output, max, clock);
            bar.Start();
            for (var i = 0; i < (max == 0 ? 4 : max); i++)
            {
                if ((bool)p["sleep"]!)
                    clock.Advance(TimeSpan.FromMilliseconds(60));
                bar.Advance();
            }
            bar.Finish();
            Assert.Equal((string)p["output"]!, output.Fetch());
        }
    }

    [Fact]
    public async Task With_progress_bar_and_the_classic_writers_match_Laravel()
    {
        var recorded = Laravel["output"]!;
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider();
        async Task<string> Run(Func<ClosureCommand, Task<int>> body, Verbosity verbosity = Verbosity.Normal)
        {
            var artisan = new Artisan(services, [CommandDescriptor.Parse("recorder", _ => new ClosureCommand(body))]);
            var output = ConsoleOutput.Buffered(verbosity);
            await artisan.RunAsync(["recorder", "--no-interaction"], output, TextReader.Null);
            output.Verbosity = Verbosity.Normal;
            return output.Fetch();
        }

        var iterable = recorded["progress"]!.AsArray().Single(static p => (string)p!["name"]! == "with_progress_bar_iterable")!;
        Assert.Equal((string)iterable["output"]!, await Run(c =>
        {
            c.WithProgressBar(["a", "b", "c"], (_, _) => Thread.Sleep(60));
            return Task.FromResult(0);
        }));

        foreach (var w in recorded["writers"]!.AsArray())
        {
            var method = (string)w!["method"]!;
            var text = await Run(c =>
            {
                switch (method)
                {
                    case "info": c.Info((string)w["arg"]!); break;
                    case "line": c.Line((string)w["arg"]!); break;
                    case "comment": c.Comment((string)w["arg"]!); break;
                    case "question": c.Question((string)w["arg"]!); break;
                    case "error": c.Error((string)w["arg"]!); break;
                    case "warn": c.Warn((string)w["arg"]!); break;
                    case "alert": c.Alert((string)w["arg"]!); break;
                    case "newLine": c.NewLine((int)w["arg"]!); break;
                    case "quiet": c.Info("hidden when quiet"); c.Error("errors too"); break;
                }
                return Task.FromResult(0);
            }, method == "quiet" ? Verbosity.Quiet : Verbosity.Normal);
            Assert.Equal((string)w["output"]!, text);
        }
    }

    [Fact]
    public async Task Components_render_as_Laravels_do()
    {
        foreach (var c in Laravel["output"]!["components"]!.AsArray())
        {
            var output = ConsoleOutput.Buffered();
            var components = new ConsoleComponents(output);
            var args = c!["args"]!.AsArray();
            switch ((string)c["method"]!)
            {
                case "info": components.Info((string)args[0]!); break;
                case "error": components.Error((string)args[0]!); break;
                case "warn": components.Warn((string)args[0]!); break;
                case "alert": components.Alert((string)args[0]!); break;
                case "success": components.Success((string)args[0]!); break;
                case "twoColumnDetail": components.TwoColumnDetail((string)args[0]!, (string)args[1]!); break;
                case "bulletList": components.BulletList(args[0]!.AsArray().Select(static a => (string)a!)); break;
                case "task":
                    var result = (bool)args[1]!;
                    await components.Task((string)args[0]!, () => result);
                    break;
            }
            var text = Regex.Replace(output.Fetch(), @" \d+(\.\d+)?ms", " {ms}");
            Assert.Equal((string)c["output"]!, text);
        }
    }

    [Fact]
    public void Questions_ask_and_validate_as_SymfonyStyle_does()
    {
        foreach (var q in Laravel["output"]!["questions"]!.AsArray())
        {
            var method = (string)q!["method"]!;
            var args = q["args"]!.AsArray();
            var answers = (string?)q["answers"];
            var output = ConsoleOutput.Buffered();
            var questions = new ConsoleQuestions(output, new StringReader(answers ?? ""), answers is not null);
            var label = $"{method} {args.ToJsonString()} {answers}";
            object? Ask()
            {
                switch (method)
                {
                    case "confirm":
                        return questions.Confirm((string)args[0]!, (bool)args[1]!);
                    case "ask":
                        return questions.Ask((string)args[0]!, args.Count > 1 ? (string?)args[1] : null);
                    default:
                        var defaultValue = args[2] is JsonValue v && v.TryGetValue<int>(out var index) ? (object)index : (string?)args[2];
                        int? attempts = args.Count > 3 && args[3] is not null ? (int)args[3]! : null;
                        if (args.Count > 4 && (bool)args[4]!)
                            return questions.Choices((string)args[0]!, args[1]!.AsArray().Select(static a => (string)a!).ToList(), defaultValue, attempts);
                        if (args[1] is JsonObject keyed)
                            return questions.Choice((string)args[0]!, keyed.Select(static p => KeyValuePair.Create(p.Key, (string)p.Value!)).ToList(), (string?)defaultValue, attempts);
                        return questions.Choice((string)args[0]!, args[1]!.AsArray().Select(static a => (string)a!).ToList(), defaultValue, attempts);
                }
            }
            if (q["error"] is { } error)
                Assert.Equal((string)error!, Assert.Throws<QuestionException>(Ask).Message);
            else
                Same(q["value"], Ask(), label);
            Assert.Equal((string)q["output"]!, output.Fetch());
        }
    }

    /// <summary>A clock whose timestamps move only when the test advances it (the progress bar's redraw throttle reads them).</summary>
    private sealed class SteppedClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2025, 3, 14, 10, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(_ticks, TimeSpan.Zero);

        public override long GetTimestamp() => _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
