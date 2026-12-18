using System.Globalization;

namespace LaraNet.Core.Cli;

/// <summary>Input that does not fit the command's definition, with Symfony's message (exit code 1).</summary>
public sealed class CommandInputException(string message) : Exception(message);

/// <summary>
/// A command's full input definition: its own arguments and options plus the options every command accepts
/// (<c>--help</c>, <c>--quiet</c>, <c>--verbose</c>, <c>--version</c>, <c>--ansi</c>/<c>--no-ansi</c>,
/// <c>--no-interaction</c> and <c>--env</c>), as Symfony merges the application definition into each command.
/// </summary>
public sealed class CommandDefinition
{
    /// <summary>The options Laravel's console adds to every command.</summary>
    public static IReadOnlyList<CommandOption> DefaultOptions { get; } =
    [
        new("help", "h", false, false, false, null, null, "Display help for the given command. When no command is given display help for the list command"),
        new("silent", null, false, false, false, null, null, "Do not output any message"),
        new("quiet", "q", false, false, false, null, null, "Only errors are displayed. All other output is suppressed"),
        new("version", "V", false, false, false, null, null, "Display this application version"),
        new("ansi", null, false, false, false, null, null, "Force (or disable --no-ansi) ANSI output"),
        new("no-ansi", null, false, false, false, null, null, "Negate the \"--ansi\" option"),
        new("no-interaction", "n", false, false, false, null, null, "Do not ask any interactive question"),
        new("env", null, true, false, false, null, null, "The environment the command should run under"),
        new("verbose", "v|vv|vvv", false, false, false, null, null, "Increase the verbosity of messages: 1 for normal output, 2 for more verbose output and 3 for debug"),
    ];

    private readonly Dictionary<string, CommandOption> _options = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _shortcuts = new(StringComparer.Ordinal);

    /// <summary>The definition of <paramref name="signature"/>, merged with <see cref="DefaultOptions"/>.</summary>
    public CommandDefinition(CommandSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        Signature = signature;
        Arguments = signature.Arguments;
        foreach (var option in signature.Options)
            AddOption(option);
        foreach (var option in DefaultOptions)
        {
            if (_options.TryGetValue(option.Name, out var mine))
            {
                if (!Same(mine, option))
                    throw new SignatureException($"An option named \"{option.Name}\" already exists.");
                continue;
            }
            foreach (var shortcut in option.Shortcuts)
                if (_shortcuts.TryGetValue(shortcut, out var owner) && owner != option.Name)
                    throw new SignatureException($"An option with shortcut \"{shortcut}\" already exists.");
            AddOption(option);
        }
        Options = [.. _options.Values];
    }

    private static bool Same(CommandOption a, CommandOption b) => a.Name == b.Name && a.Shortcut == b.Shortcut && a.AcceptsValue == b.AcceptsValue && a.IsArray == b.IsArray;

    private void AddOption(CommandOption option)
    {
        _options[option.Name] = option;
        foreach (var shortcut in option.Shortcuts)
            _shortcuts[shortcut] = option.Name;
    }

    /// <summary>The command's own signature.</summary>
    public CommandSignature Signature { get; }

    /// <summary>The arguments, in order.</summary>
    public IReadOnlyList<CommandArgument> Arguments { get; }

    /// <summary>The command's options, then the default ones.</summary>
    public IReadOnlyList<CommandOption> Options { get; }

    /// <summary>The option named <paramref name="name"/>, or null.</summary>
    public CommandOption? Option(string name) => _options.GetValueOrDefault(name);

    /// <summary>The option a shortcut letter stands for, or null.</summary>
    public CommandOption? OptionForShortcut(string shortcut) => _shortcuts.TryGetValue(shortcut, out var name) ? _options[name] : null;

    /// <summary>The argument named <paramref name="name"/>, or null.</summary>
    public CommandArgument? Argument(string name) => Arguments.FirstOrDefault(a => a.Name == name);
}

/// <summary>
/// The parsed input of one command run (Symfony's <c>ArgvInput</c> or <c>ArrayInput</c>): its argument and option
/// values, with the defaults filled in. Argument values are strings, or string arrays for array arguments; option values
/// are booleans for flags, strings (or null) for value options and string arrays for array options.
/// </summary>
public sealed class CommandInput
{
    private readonly Dictionary<string, object?> _arguments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> _options = new(StringComparer.Ordinal);

    private CommandInput(CommandDefinition definition) => Definition = definition;

    /// <summary>The definition the input was parsed against.</summary>
    public CommandDefinition Definition { get; }

    /// <summary>Whether questions may be asked (false with <c>--no-interaction</c>, when input is redirected, or in <c>Artisan.Call</c>).</summary>
    public bool IsInteractive { get; set; } = true;

    /// <summary>The command line, as given.</summary>
    public IReadOnlyList<string> Tokens { get; private init; } = [];

    /// <summary>
    /// Parses command-line tokens (the command name excluded) as Symfony's <c>ArgvInput</c> does: <c>--name=value</c>,
    /// <c>--name value</c>, <c>-x</c>, <c>-xvalue</c>, grouped flags (<c>-fd</c>), <c>--</c> ending the options, and
    /// array arguments and options collecting every value. Throws <see cref="CommandInputException"/>.
    /// </summary>
    public static CommandInput Parse(CommandDefinition definition, IReadOnlyList<string> tokens, string? commandName = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(tokens);
        var input = new CommandInput(definition) { Tokens = tokens };
        var parsed = new Queue<string>(tokens);
        var parseOptions = true;
        var argumentCount = 0;
        while (parsed.Count > 0)
        {
            var token = parsed.Dequeue();
            if (parseOptions && token.Length == 0)
                ParseArgument(token);
            else if (parseOptions && token == "--")
                parseOptions = false;
            else if (parseOptions && token.StartsWith("--", StringComparison.Ordinal))
                ParseLongOption(token);
            else if (parseOptions && token[0] == '-' && token != "-")
                ParseShortOption(token);
            else
                ParseArgument(token);
        }
        input.Validate();
        return input;

        void ParseShortOption(string token)
        {
            var name = token[1..];
            if (name.Length > 1)
            {
                if (definition.OptionForShortcut(name[..1]) is { AcceptsValue: true } valued)
                    AddLongOption(valued.Name, name[1..]);
                else
                    ParseShortOptionSet(name);
            }
            else
            {
                AddShortOption(name, null);
            }
        }

        void ParseShortOptionSet(string name)
        {
            for (var i = 0; i < name.Length; i++)
            {
                var option = definition.OptionForShortcut(name[i].ToString())
                    ?? throw new CommandInputException($"The \"-{char.ConvertFromUtf32(char.ConvertToUtf32(name, i))}\" option does not exist.");
                if (option.AcceptsValue)
                {
                    AddLongOption(option.Name, i == name.Length - 1 ? null : name[(i + 1)..]);
                    break;
                }
                AddLongOption(option.Name, null);
            }
        }

        void ParseLongOption(string token)
        {
            var name = token[2..];
            var equals = name.IndexOf('=');
            if (equals >= 0)
                AddLongOption(name[..equals], name[(equals + 1)..]);
            else
                AddLongOption(name, null);
        }

        void AddShortOption(string shortcut, string? value)
        {
            var option = definition.OptionForShortcut(shortcut) ?? throw new CommandInputException($"The \"-{shortcut}\" option does not exist.");
            AddLongOption(option.Name, value);
        }

        void AddLongOption(string name, string? value)
        {
            var option = definition.Option(name);
            if (option is null)
            {
                // --no-ansi is the negation of --ansi.
                throw new CommandInputException($"The \"--{name}\" option does not exist.");
            }
            if (value is not null && !option.AcceptsValue)
                throw new CommandInputException($"The \"--{name}\" option does not accept a value.");
            if (value is null && option.AcceptsValue && parsed.Count > 0)
            {
                var next = parsed.Peek();
                if ((next.Length > 0 && next[0] != '-') || next.Length == 0)
                    value = parsed.Dequeue();
            }
            object? stored = value;
            if (value is null)
            {
                if (option.ValueRequired)
                    throw new CommandInputException($"The \"--{name}\" option requires a value.");
                if (!option.IsArray && !option.AcceptsValue)
                    stored = true;
            }
            if (option.IsArray)
            {
                var list = input._options.TryGetValue(name, out var existing) && existing is List<string?> l ? l : [];
                list.Add(value);
                input._options[name] = list;
            }
            else
            {
                input._options[name] = stored;
            }
        }

        void ParseArgument(string token)
        {
            var c = argumentCount;
            if (c < definition.Arguments.Count)
            {
                var argument = definition.Arguments[c];
                input._arguments[argument.Name] = argument.IsArray ? new List<string> { token } : token;
                argumentCount++;
            }
            else if (c - 1 >= 0 && c - 1 < definition.Arguments.Count && definition.Arguments[c - 1].IsArray)
            {
                ((List<string>)input._arguments[definition.Arguments[c - 1].Name]!).Add(token);
            }
            else if (definition.Arguments.Count > 0)
            {
                var expected = string.Join("\" \"", definition.Arguments.Select(static a => a.Name));
                throw new CommandInputException(commandName is null
                    ? $"Too many arguments, expected arguments \"{expected}\"."
                    : $"Too many arguments to \"{commandName}\" command, expected arguments \"{expected}\".");
            }
            else
            {
                throw new CommandInputException(commandName is null
                    ? $"No arguments expected, got \"{token}\"."
                    : $"No arguments expected for \"{commandName}\" command, got \"{token}\".");
            }
        }
    }

    /// <summary>
    /// Builds input from named parameters, as <c>Artisan::call('name', ['user' =&gt; 1, '--queue' =&gt; 'high'])</c> does
    /// (Symfony's <c>ArrayInput</c>): keys starting with <c>--</c> or <c>-</c> are options, others arguments. Values may be
    /// strings, numbers, booleans (for flags) or sequences (for array arguments and options).
    /// </summary>
    public static CommandInput FromParameters(CommandDefinition definition, IEnumerable<KeyValuePair<string, object?>> parameters)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(parameters);
        var input = new CommandInput(definition) { IsInteractive = false };
        foreach (var (key, raw) in parameters)
        {
            if (key == "--")
                break;
            if (key.StartsWith("--", StringComparison.Ordinal))
                AddOption(key[2..], raw);
            else if (key.StartsWith('-'))
                AddOption((definition.OptionForShortcut(key[1..]) ?? throw new CommandInputException($"The \"-{key[1..]}\" option does not exist.")).Name, raw);
            else
            {
                var argument = definition.Argument(key) ?? throw new CommandInputException($"The \"{key}\" argument does not exist.");
                input._arguments[key] = argument.IsArray ? ToList(raw) : ToText(raw);
            }
        }
        input.Validate();
        return input;

        void AddOption(string name, object? raw)
        {
            var option = definition.Option(name) ?? throw new CommandInputException($"The \"--{name}\" option does not exist.");
            if (!option.AcceptsValue)
            {
                if (raw is not (null or bool))
                    throw new CommandInputException($"The \"--{name}\" option does not accept a value.");
                input._options[name] = raw is not false;
                return;
            }
            if (raw is null && option.ValueRequired)
                throw new CommandInputException($"The \"--{name}\" option requires a value.");
            input._options[name] = option.IsArray ? ToList(raw).Cast<string?>().ToList() : ToText(raw);
        }
    }

    private static string? ToText(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "1" : "",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static List<string> ToList(object? value) => value switch
    {
        null => [],
        string s => [s],
        System.Collections.IEnumerable sequence => sequence.Cast<object?>().Select(static v => ToText(v) ?? "").ToList(),
        _ => [ToText(value) ?? ""],
    };

    private void Validate()
    {
        var missing = Definition.Arguments.Where(a => a.Required && !_arguments.ContainsKey(a.Name)).Select(static a => a.Name).ToList();
        if (missing.Count > 0)
            throw new CommandInputException($"Not enough arguments (missing: \"{string.Join(", ", missing)}\").");
    }

    /// <summary>True when the definition has the argument.</summary>
    public bool HasArgument(string name) => Definition.Argument(name) is not null;

    /// <summary>True when the definition has the option.</summary>
    public bool HasOption(string name) => Definition.Option(name) is not null;

    /// <summary>
    /// An argument's value (Symfony's <c>getArgument</c>): the string given, a list for an array argument, or the default.
    /// Throws <see cref="ArgumentException"/> for an argument the command does not define.
    /// </summary>
    public object? Argument(string name)
    {
        var argument = Definition.Argument(name) ?? throw new ArgumentException($"The \"{name}\" argument does not exist.", nameof(name));
        if (_arguments.TryGetValue(name, out var value))
            return value;
        return argument.IsArray ? argument.Defaults : argument.Default;
    }

    /// <summary>An option's value (Symfony's <c>getOption</c>): a flag's boolean, a value or null, a list, or the default.</summary>
    public object? Option(string name)
    {
        var option = Definition.Option(name) ?? throw new ArgumentException($"The \"{name}\" option does not exist.", nameof(name));
        if (_options.TryGetValue(name, out var value))
            return value;
        if (!option.AcceptsValue)
            return false;
        return option.IsArray ? option.Defaults : option.Default;
    }

    /// <summary>True when the option was given on the command line (Symfony's <c>hasParameterOption</c>).</summary>
    public bool OptionGiven(string name) => _options.ContainsKey(name);

    /// <summary>Every argument with its value (defaults included), in definition order.</summary>
    public IReadOnlyDictionary<string, object?> Arguments() => Definition.Arguments.ToDictionary(static a => a.Name, a => Argument(a.Name), StringComparer.Ordinal);

    /// <summary>Every option with its value (defaults included).</summary>
    public IReadOnlyDictionary<string, object?> Options() => Definition.Options.ToDictionary(static o => o.Name, o => Option(o.Name), StringComparer.Ordinal);

    /// <summary>Sets an argument's value (Symfony's <c>setArgument</c>), for a command that prompts for missing input.</summary>
    public void SetArgument(string name, object? value) => _arguments[name] = value;

    /// <summary>Sets an option's value.</summary>
    public void SetOption(string name, object? value) => _options[name] = value;
}
