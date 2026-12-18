using System.Globalization;

namespace LaraNet.Core.Cli;

/// <summary>
/// Declares a console command with Laravel's signature syntax, as <c>protected $signature</c> does:
/// <c>[Signature("mail:send {user} {--queue=default : The queue}")]</c>. The source generator parses the signature at build
/// time (LN340–LN343 for invalid ones) and registers the command, so no reflection is used at run time.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SignatureAttribute(string signature) : Attribute
{
    /// <summary>The signature: the name, then <c>{argument}</c> and <c>{--option}</c> tokens.</summary>
    public string Signature { get; } = signature;

    /// <summary>The one-line description <c>list</c> shows.</summary>
    public string Description { get; set; } = "";

    /// <summary>The longer text <c>help</c> shows.</summary>
    public string Help { get; set; } = "";

    /// <summary>True to leave the command out of <c>list</c>.</summary>
    public bool Hidden { get; set; }

    /// <summary>Other names the command answers to, separated by <c>|</c>.</summary>
    public string Aliases { get; set; } = "";
}

/// <summary>
/// A registered command: its parsed signature and how to create it. The generator emits one per <see cref="SignatureAttribute"/>
/// class; <see cref="Artisan"/> also takes closure commands and descriptors registered by packages.
/// </summary>
public sealed class CommandDescriptor
{
    private CommandDefinition? _definition;

    /// <summary>A command created by <paramref name="factory"/>.</summary>
    public CommandDescriptor(CommandSignature signature, Func<IServiceProvider, Command> factory, string description = "", string help = "", bool hidden = false, IReadOnlyList<string>? aliases = null, Type? type = null)
    {
        Signature = signature ?? throw new ArgumentNullException(nameof(signature));
        Factory = factory ?? throw new ArgumentNullException(nameof(factory));
        Description = description;
        Help = help;
        Hidden = hidden;
        Aliases = aliases ?? [];
        Type = type;
    }

    /// <summary>A descriptor from a signature string, parsed now (closure commands and package commands).</summary>
    public static CommandDescriptor Parse(string signature, Func<IServiceProvider, Command> factory, string description = "", string help = "", bool hidden = false, IReadOnlyList<string>? aliases = null, Type? type = null)
        => new(SignatureParser.Parse(signature), factory, description, help, hidden, aliases, type);

    /// <summary>The command's name, such as <c>mail:send</c>.</summary>
    public string Name => Signature.Name;

    public CommandSignature Signature { get; }

    /// <summary>The signature merged with the options every command takes.</summary>
    public CommandDefinition Definition => _definition ??= new CommandDefinition(Signature);

    public Func<IServiceProvider, Command> Factory { get; }

    public string Description { get; }

    public string Help { get; }

    public bool Hidden { get; }

    public IReadOnlyList<string> Aliases { get; }

    /// <summary>The command class, when there is one (null for closures).</summary>
    public Type? Type { get; }
}

/// <summary>
/// A console command (Laravel's <c>Illuminate\Console\Command</c>). Declare the signature with <see cref="SignatureAttribute"/>
/// and override <see cref="HandleAsync"/>; read input with <see cref="Argument"/> and <see cref="Option"/>, and write with
/// <see cref="Info"/>, <see cref="Error"/>, <see cref="Table"/>, <see cref="Components"/> and the question helpers.
/// Constructor parameters are resolved from the container.
/// </summary>
public abstract class Command
{
    private CommandContext? _context;

    /// <summary>Exit code 0.</summary>
    public const int Success = 0;

    /// <summary>Exit code 1.</summary>
    public const int Failure = 1;

    /// <summary>Exit code 2.</summary>
    public const int Invalid = 2;

    /// <summary>The run this command is part of; set by <see cref="Artisan"/> before <see cref="HandleAsync"/>.</summary>
    public CommandContext Context
    {
        get => _context ?? throw new InvalidOperationException("The command is not running: run it through Artisan.");
        internal set => _context = value;
    }

    /// <summary>The parsed input.</summary>
    public CommandInput Input => Context.Input;

    /// <summary>The output.</summary>
    public ConsoleOutput Output => Context.Output;

    /// <summary>Laravel's <c>$this-&gt;components</c>.</summary>
    public ConsoleComponents Components => Context.Components;

    /// <summary>The application's services.</summary>
    public IServiceProvider Services => Context.Services;

    /// <summary>The token the command should stop on (Ctrl+C, or the caller's).</summary>
    public CancellationToken CancellationToken => Context.CancellationToken;

    /// <summary>The command's name.</summary>
    public string Name => Context.Descriptor.Name;

    /// <summary>Runs the command; returns the exit code.</summary>
    public abstract Task<int> HandleAsync();

    // ----- Input -----

    /// <summary>A string argument's value (null when it was not given and has no default).</summary>
    public string? Argument(string name) => Input.Argument(name) switch
    {
        null => null,
        string s => s,
        IEnumerable<string> list => string.Join(' ', list),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture),
    };

    /// <summary>An array argument's values.</summary>
    public IReadOnlyList<string> ArgumentValues(string name) => Input.Argument(name) switch
    {
        null => [],
        string s => [s],
        IEnumerable<string> list => [.. list],
        _ => [],
    };

    /// <summary>Every argument with its value.</summary>
    public IReadOnlyDictionary<string, object?> Arguments() => Input.Arguments();

    /// <summary>A value option's value (null when not given and no default); a flag gives <c>"1"</c> or null.</summary>
    public string? Option(string name) => Input.Option(name) switch
    {
        null => null,
        string s => s,
        true => "1",
        false => null,
        IEnumerable<string?> list => string.Join(',', list),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture),
    };

    /// <summary>A flag's value, or whether a value option has a non-empty value.</summary>
    public bool Flag(string name) => Input.Option(name) switch
    {
        bool b => b,
        null => false,
        string s => s.Length > 0,
        IEnumerable<string?> list => list.Any(),
        _ => true,
    };

    /// <summary>An array option's values.</summary>
    public IReadOnlyList<string?> OptionValues(string name) => Input.Option(name) switch
    {
        null => [],
        string s => [s],
        IEnumerable<string?> list => [.. list],
        _ => [],
    };

    /// <summary>Every option with its value.</summary>
    public IReadOnlyDictionary<string, object?> Options() => Input.Options();

    /// <summary>True when the option was given (Laravel's <c>hasOption</c> checks the definition; this checks the command line).</summary>
    public bool OptionGiven(string name) => Input.OptionGiven(name);

    /// <summary>True when the command defines the argument.</summary>
    public bool HasArgument(string name) => Input.HasArgument(name);

    /// <summary>True when the command defines the option.</summary>
    public bool HasOption(string name) => Input.HasOption(name);

    // ----- Output -----

    /// <summary>Writes a line in a style (Laravel's <c>line($string, $style)</c>).</summary>
    public void Line(string message, string? style = null, Verbosity verbosity = Verbosity.Normal)
        => Output.WriteLine(style is null ? message : $"<{style}>{message}</{style}>", verbosity);

    /// <summary>A green line.</summary>
    public void Info(string message, Verbosity verbosity = Verbosity.Normal) => Line(message, "info", verbosity);

    /// <summary>A yellow line.</summary>
    public void Comment(string message, Verbosity verbosity = Verbosity.Normal) => Line(message, "comment", verbosity);

    /// <summary>Black on cyan.</summary>
    public void Question(string message, Verbosity verbosity = Verbosity.Normal) => Line(message, "question", verbosity);

    /// <summary>White on red.</summary>
    public void Error(string message, Verbosity verbosity = Verbosity.Normal) => Line(message, "error", verbosity);

    /// <summary>A yellow warning line.</summary>
    public void Warn(string message, Verbosity verbosity = Verbosity.Normal) => Line(message, "warning", verbosity);

    /// <summary>The message in a box of asterisks.</summary>
    public void Alert(string message, Verbosity verbosity = Verbosity.Normal)
    {
        var length = TextWidth.Length(OutputFormatter.Strip(message)) + 12;
        Comment(new string('*', length), verbosity);
        Comment("*     " + message + "     *", verbosity);
        Comment(new string('*', length), verbosity);
        Comment("", verbosity);
    }

    /// <summary>Empty lines.</summary>
    public void NewLine(int count = 1)
    {
        for (var i = 0; i < count; i++)
            Output.WriteLine();
    }

    /// <summary>A table (Symfony's table helper, <c>default</c> style unless another is named).</summary>
    public void Table(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<object?>> rows, string style = "default")
        => TableRenderer.Render(Output, headers, rows, TableStyle.Named(style));

    /// <summary>A progress bar over <paramref name="max"/> steps, not started.</summary>
    public ProgressBar CreateProgressBar(int max = 0) => new(Output, max);

    /// <summary>Runs <paramref name="step"/> for each item with a progress bar, as Laravel's <c>withProgressBar</c>.</summary>
    public void WithProgressBar<T>(IReadOnlyCollection<T> items, Action<T, ProgressBar> step)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(step);
        var bar = CreateProgressBar(items.Count);
        bar.Start();
        foreach (var item in items)
        {
            step(item, bar);
            bar.Advance();
        }
        bar.Finish();
    }

    // ----- Questions -----

    /// <summary>Asks for text.</summary>
    public string? Ask(string question, string? @default = null) => Context.Questions.Ask(question, @default);

    /// <summary>Asks for text without echoing it.</summary>
    public string? Secret(string question, bool fallback = true) => Context.Questions.Secret(question, fallback);

    /// <summary>A yes/no question.</summary>
    public bool Confirm(string question, bool @default = false) => Context.Questions.Confirm(question, @default);

    /// <summary>A choice from a list; returns the chosen value.</summary>
    public string Choice(string question, IReadOnlyList<string> choices, object? @default = null, int? attempts = null)
        => Context.Questions.Choice(question, choices, @default, attempts);

    /// <summary>Asks with suggestions.</summary>
    public string? Anticipate(string question, IEnumerable<string> choices, string? @default = null)
        => Context.Questions.Anticipate(question, choices, @default);

    // ----- Calling other commands -----

    /// <summary>Runs another command with this command's output (Laravel's <c>$this-&gt;call</c>).</summary>
    public Task<int> CallAsync(string command, IEnumerable<KeyValuePair<string, object?>>? parameters = null)
        => Context.Artisan.RunCommandAsync(command, parameters ?? [], Output, Services, CancellationToken);

    /// <summary>Runs another command and discards its output.</summary>
    public Task<int> CallSilentlyAsync(string command, IEnumerable<KeyValuePair<string, object?>>? parameters = null)
        => Context.Artisan.RunCommandAsync(command, parameters ?? [], new ConsoleOutput(TextWriter.Null, Verbosity.Quiet), Services, CancellationToken);
}

/// <summary>Everything a running command works with.</summary>
public sealed class CommandContext
{
    private ConsoleComponents? _components;
    private ConsoleQuestions? _questions;

    internal CommandContext(Artisan artisan, CommandDescriptor descriptor, CommandInput input, ConsoleOutput output, TextReader reader, IServiceProvider services, CancellationToken cancellationToken)
    {
        Artisan = artisan;
        Descriptor = descriptor;
        Input = input;
        Output = output;
        Reader = reader;
        Services = services;
        CancellationToken = cancellationToken;
    }

    public Artisan Artisan { get; }

    public CommandDescriptor Descriptor { get; }

    public CommandInput Input { get; }

    public ConsoleOutput Output { get; }

    /// <summary>Where answers to questions are read from.</summary>
    public TextReader Reader { get; }

    public IServiceProvider Services { get; }

    public CancellationToken CancellationToken { get; }

    public ConsoleComponents Components => _components ??= new ConsoleComponents(Output);

    public ConsoleQuestions Questions => _questions ??= new ConsoleQuestions(Output, Reader, Input.IsInteractive);
}

/// <summary>A command defined by a delegate (Laravel's <c>Artisan::command('name {arg}', fn () =&gt; ...)</c>).</summary>
public sealed class ClosureCommand(Func<ClosureCommand, Task<int>> handler) : Command
{
    /// <inheritdoc/>
    public override Task<int> HandleAsync() => handler(this);
}
