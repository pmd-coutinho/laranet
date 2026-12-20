using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using LaraNet.Core.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Cli;

/// <summary>The command or namespace is unknown or ambiguous (Symfony's <c>CommandNotFoundException</c>).</summary>
public sealed class CommandNotFoundException(string message, IReadOnlyList<string> alternatives) : Exception(message)
{
    /// <summary>The names suggested instead.</summary>
    public IReadOnlyList<string> Alternatives { get; } = alternatives;
}

/// <summary>
/// The commands every assembly declares with <see cref="SignatureAttribute"/>. The source generator adds them from a module
/// initializer, so the list is complete before <c>Main</c> runs.
/// </summary>
public static class CommandRegistry
{
    private static readonly List<CommandDescriptor> Registered = [];
    private static readonly Lock Gate = new();

    /// <summary>Adds a command (called by generated code).</summary>
    public static void Add(CommandDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (Gate)
            Registered.Add(descriptor);
    }

    /// <summary>Every registered command.</summary>
    public static IReadOnlyList<CommandDescriptor> All
    {
        get
        {
            lock (Gate)
                return [.. Registered];
        }
    }
}

/// <summary>
/// The Artisan console (Laravel's <c>Illuminate\Console\Application</c> over Symfony's): finds a command by name, alias or
/// abbreviation, parses its input, runs it and renders errors as Laravel does. <c>list</c> and <c>help</c> are built in.
/// One instance is registered in the container; <see cref="CallAsync(string, IEnumerable{KeyValuePair{string, object?}}?, ConsoleOutput?, CancellationToken)"/>
/// is <c>Artisan::call</c>.
/// </summary>
public sealed class Artisan
{
    private readonly Dictionary<string, CommandDescriptor> _commands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CommandDescriptor> _aliases = new(StringComparer.Ordinal);
    private ConsoleOutput? _lastOutput;
    private readonly CommandDescriptor[] _builtIns;

    /// <summary>True for Artisan's own <c>list</c> and <c>help</c> (not an application command that replaced them).</summary>
    internal bool IsBuiltIn(CommandDescriptor descriptor) => Array.Exists(_builtIns, d => ReferenceEquals(d, descriptor));

    /// <summary>A console over <paramref name="commands"/>; later commands replace earlier ones with the same name.</summary>
    public Artisan(IServiceProvider services, IEnumerable<CommandDescriptor> commands, string name = "LaraNet Framework", string? version = null)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        ApplicationName = name;
        Version = version ?? FrameworkVersion();
        _builtIns = [BuiltInCommands.List(), BuiltInCommands.Help()];
        foreach (var builtIn in _builtIns)
            Add(builtIn);
        foreach (var command in commands)
            Add(command);
    }

    /// <summary>The services commands are created from.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Shown by <c>list</c> and <c>--version</c>.</summary>
    public string ApplicationName { get; }

    public string Version { get; }

    /// <summary>Where questions read answers when the caller gives no reader (standard input by default).</summary>
    public TextReader Input { get; set; } = System.Console.In;

    /// <summary>Every command, by name.</summary>
    public IReadOnlyDictionary<string, CommandDescriptor> Commands => _commands;

    /// <summary>Adds or replaces a command.</summary>
    public void Add(CommandDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        _commands[descriptor.Name] = descriptor;
        foreach (var alias in descriptor.Aliases)
            _aliases[alias] = descriptor;
    }

    /// <summary>True when <paramref name="name"/> is a command's name or alias.</summary>
    public bool Has(string name) => _commands.ContainsKey(name) || _aliases.ContainsKey(name);

    /// <summary>The <c>LaraNet</c> assembly's informational version, without build metadata.</summary>
    public static string FrameworkVersion()
    {
        var version = typeof(Artisan).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    /// <summary>
    /// Runs a command line (<c>artisan migrate --force</c> without <c>artisan</c>) and returns the exit code. Output goes to
    /// standard output, errors to standard error, unless <paramref name="output"/> is given. As Laravel's console kernel,
    /// an exception from the command is logged (unless it is an input error), rendered and returns exit code 1.
    /// </summary>
    public async Task<int> RunAsync(IReadOnlyList<string> args, ConsoleOutput? output = null, TextReader? input = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        output ??= StandardOutput();
        input ??= Input;
        ConfigureOutput(args, output);
        var interactive = !HasParameterOption(args, "--no-interaction", "-n")
            && (!ReferenceEquals(input, System.Console.In) || !System.Console.IsInputRedirected);

        var nameIndex = FirstArgument(args);
        var name = nameIndex < 0 ? null : args[nameIndex];
        var wantsHelp = HasParameterOption(args, "--help", "-h");
        // Symfony's Application::doRun: --version or -V anywhere before "--" prints the version and runs nothing, even after
        // a command name (`artisan migrate -V` does not migrate).
        if (HasParameterOption(args, "--version", "-V"))
        {
            output.WriteLine(LongVersion());
            return 0;
        }

        CommandDescriptor? descriptor = null;
        try
        {
            if (wantsHelp)
            {
                // `artisan cmd --help` is `artisan help cmd`; `artisan --help` is `artisan help list`.
                descriptor = Find("help");
                var target = name is null ? "list" : Find(name).Name;
                return await RunDescriptorAsync(descriptor, CommandInput.Parse(descriptor.Definition, [target], "help"), output, input, interactive, Services, cancellationToken).ConfigureAwait(false);
            }
            descriptor = Find(name ?? "list");
            var tokens = new List<string>(args.Count);
            for (var i = 0; i < args.Count; i++)
            {
                if (i != nameIndex)
                    tokens.Add(args[i]);
            }
            var parsed = CommandInput.Parse(descriptor.Definition, tokens, descriptor.Name);
            return await RunDescriptorAsync(descriptor, parsed, output, input, interactive, Services, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The console kernel's handle(): report the exception (input errors are not reported), render it, exit 1.
            if (e is not (CommandNotFoundException or CommandInputException or QuestionException))
                Services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Console")
                    .LogError(e, "The command [{Command}] failed.", descriptor?.Name);
            RenderException(e, output.ErrorOutput ?? output, descriptor);
            return 1;
        }
    }

    /// <summary>
    /// Runs a command by name with named parameters (<c>Artisan::call</c>): the output is captured and kept for
    /// <see cref="Output"/>. Parameters use <c>--option</c> keys for options and bare keys for arguments.
    /// </summary>
    public async Task<int> CallAsync(string command, IEnumerable<KeyValuePair<string, object?>>? parameters = null, ConsoleOutput? output = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        _lastOutput = output ?? ConsoleOutput.Buffered();
        if (parameters is null && command.Contains(' ', StringComparison.Ordinal))
        {
            // Artisan::call('mail:send 1 --queue=default'): the string is a command line.
            var tokens = Tokenize(command);
            return await RunAsync(tokens, _lastOutput, TextReader.Null, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            return await RunCommandAsync(command, parameters ?? [], _lastOutput, Services, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CommandNotFoundException or CommandInputException or QuestionException)
        {
            RenderException(e, _lastOutput, null);
            return 1;
        }
    }

    /// <summary>Runs a command synchronously (<c>Artisan::call</c> from synchronous code).</summary>
    public int Call(string command, IEnumerable<KeyValuePair<string, object?>>? parameters = null)
        => CallAsync(command, parameters).GetAwaiter().GetResult();

    /// <summary>The output of the last <see cref="CallAsync(string, IEnumerable{KeyValuePair{string, object?}}?, ConsoleOutput?, CancellationToken)"/>.</summary>
    public string Output() => _lastOutput?.Fetch() ?? "";

    /// <summary>Finds and runs a command with named parameters; throws on unknown commands and invalid input.</summary>
    public Task<int> RunCommandAsync(string command, IEnumerable<KeyValuePair<string, object?>> parameters, ConsoleOutput output, IServiceProvider services, CancellationToken cancellationToken)
    {
        var descriptor = Find(command);
        var list = parameters.ToList();
        ConfigureOutput(list.Where(static p => p.Key.StartsWith('-') && p.Value is not false).Select(static p => p.Key).ToList(), output);
        var input = CommandInput.FromParameters(descriptor.Definition, list);
        return RunDescriptorAsync(descriptor, input, output, TextReader.Null, interactive: false, services, cancellationToken);
    }

    /// <summary>Runs a command line already split into tokens, the command name first.</summary>
    public Task<int> RunCommandLineAsync(IReadOnlyList<string> tokens, ConsoleOutput output, CancellationToken cancellationToken = default)
        => RunAsync([.. tokens, "--no-interaction"], output, TextReader.Null, cancellationToken);

    private async Task<int> RunDescriptorAsync(CommandDescriptor descriptor, CommandInput input, ConsoleOutput output, TextReader reader, bool interactive, IServiceProvider services, CancellationToken cancellationToken)
    {
        input.IsInteractive = interactive && input.IsInteractive;
        var command = descriptor.Factory(services);
        command.Context = new CommandContext(this, descriptor, input, output, reader, services, cancellationToken);
        var events = services.GetService<IEventDispatcher>() as EventDispatcher;
        if (events is not null && events.HasListeners<CommandStarting>())
        {
            try { events.Dispatch(new CommandStarting(descriptor.Name, input)); }
            catch { /* Observability must never break CLI commands. */ }
        }
        var trackFinished = events is not null && events.HasListeners<CommandFinished>();
        var startTs = trackFinished ? Stopwatch.GetTimestamp() : 0;
        var exitCode = 1;
        try
        {
            exitCode = await command.HandleAsync().ConfigureAwait(false);
            return exitCode;
        }
        finally
        {
            if (trackFinished)
            {
                try { events!.Dispatch(new CommandFinished(descriptor.Name, input, exitCode, Stopwatch.GetElapsedTime(startTs))); }
                catch { /* Observability must never break CLI commands. */ }
            }
        }
    }

    /// <summary>Symfony's <c>configureIO</c>: verbosity and colours from the global options.</summary>
    private static void ConfigureOutput(IReadOnlyList<string> args, ConsoleOutput output)
    {
        if (HasFlag(args, "--ansi"))
            output.Decorated = true;
        else if (HasFlag(args, "--no-ansi"))
            output.Decorated = false;
        if (HasFlag(args, "--silent"))
            output.Verbosity = Verbosity.Silent;
        else if (HasFlag(args, "--quiet", "-q"))
            output.Verbosity = Verbosity.Quiet;
        else if (HasFlag(args, "-vvv", "--verbose=3"))
            output.Verbosity = Verbosity.Debug;
        else if (HasFlag(args, "-vv", "--verbose=2"))
            output.Verbosity = Verbosity.VeryVerbose;
        else if (HasFlag(args, "-v", "--verbose", "--verbose=1"))
            output.Verbosity = Verbosity.Verbose;
    }

    /// <summary>
    /// Symfony's <c>ArgvInput::hasParameterOption($values, onlyParams: true)</c>: a token before <c>--</c> is the option
    /// itself, <c>--option=…</c> for a long option, or starts with the short option (<c>-Vq</c>).
    /// </summary>
    private static bool HasFlag(IReadOnlyList<string> args, params string[] names)
    {
        foreach (var arg in args)
        {
            if (arg == "--")
                return false;
            if (Array.IndexOf(names, arg) >= 0)
                return true;
        }
        return false;
    }

    internal static bool HasParameterOption(IReadOnlyList<string> args, params string[] values)
    {
        foreach (var token in args)
        {
            if (token == "--")
                return false;
            foreach (var value in values)
            {
                var leading = value.StartsWith("--", StringComparison.Ordinal) ? value + "=" : value;
                if (token == value || token.StartsWith(leading, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Symfony's <c>ArgvInput::getFirstArgument</c>: the first token that is not an option or an option's value.</summary>
    internal static int FirstArgument(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (token == "--")
                return i + 1 < args.Count ? i + 1 : -1;
            if (token.Length > 0 && token[0] == '-')
            {
                // --env takes a value; skip it when it is separate.
                if (token == "--env" && i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                    i++;
                continue;
            }
            return i;
        }
        return -1;
    }

    /// <summary>"LaraNet Framework &lt;info&gt;1.0.0&lt;/info&gt;".</summary>
    public string LongVersion() => $"{ApplicationName} <info>{Version}</info>";

    /// <summary>A console on standard output, with errors on standard error.</summary>
    public static ConsoleOutput StandardOutput()
    {
        var decorated = !System.Console.IsOutputRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null;
        var stdout = new ConsoleOutput(System.Console.Out, decorated: decorated);
        stdout.ErrorOutput = new ConsoleOutput(System.Console.Error, decorated: !System.Console.IsErrorRedirected && Environment.GetEnvironmentVariable("NO_COLOR") is null);
        return stdout;
    }

    // ----- Finding commands (Symfony's Application::find) -----

    /// <summary>The command named <paramref name="name"/>, an alias, or an unambiguous abbreviation (<c>mig:st</c>).</summary>
    public CommandDescriptor Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_commands.TryGetValue(name, out var exact) || _aliases.TryGetValue(name, out exact))
            return exact;

        var all = _commands.Keys.Concat(_aliases.Keys).ToList();
        var expr = AbbreviationPattern(name);
        var matches = all.Where(n => Regex.IsMatch(n, "^" + expr, RegexOptions.CultureInvariant)).ToList();
        if (matches.Count == 0)
            matches = all.Where(n => Regex.IsMatch(n, "^" + expr, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)).ToList();

        if (matches.Count == 0 || !matches.Any(n => Regex.IsMatch(n, "^" + expr + "$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)))
        {
            var colon = name.LastIndexOf(':');
            if (colon >= 0)
                FindNamespace(name[..colon]);
            var message = $"Command \"{name}\" is not defined.";
            var alternatives = FindAlternatives(name, all).Where(a => !Get(a).Hidden).ToList();
            if (alternatives.Count > 0)
                message += (alternatives.Count == 1 ? "\n\nDid you mean this?\n    " : "\n\nDid you mean one of these?\n    ") + string.Join("\n    ", alternatives);
            throw new CommandNotFoundException(message, alternatives);
        }

        if (matches.Count > 1)
        {
            // Aliases of a command that is already on the list do not count.
            var names = matches.ToHashSet(StringComparer.Ordinal);
            matches = matches.Where(n => Get(n).Name == n || !names.Contains(Get(n).Name)).Select(n => n).Distinct(StringComparer.Ordinal).ToList();
            matches = matches.Where(n => !Get(n).Hidden).ToList();
            if (matches.Count > 1)
            {
                var usable = ConsoleOutput.TerminalWidth() - 10;
                var maxLength = matches.Max(static m => TextWidth.Of(m));
                var suggestions = matches.Select(m =>
                {
                    var line = m.PadRight(maxLength) + " " + Get(m).Description;
                    return TextWidth.Of(line) > usable ? line[..Math.Max(0, usable - 3)] + "..." : line;
                });
                throw new CommandNotFoundException($"Command \"{name}\" is ambiguous.\nDid you mean one of these?\n    {string.Join("\n    ", suggestions)}.", matches);
            }
            if (matches.Count == 0)
                throw new CommandNotFoundException($"The command \"{name}\" does not exist.", []);
        }

        var found = Get(matches[0]);
        if (found.Hidden && found.Name != name)
            throw new CommandNotFoundException($"The command \"{name}\" does not exist.", []);
        return found;
    }

    private CommandDescriptor Get(string nameOrAlias) => _commands.TryGetValue(nameOrAlias, out var d) ? d : _aliases[nameOrAlias];

    private static string AbbreviationPattern(string name)
        => string.Join("[^:]*:", name.Split(':').Select(Regex.Escape)) + "[^:]*";

    /// <summary>Every namespace (<c>make</c>, <c>queue</c>, <c>schedule</c>, …) of the visible commands.</summary>
    public IReadOnlyList<string> Namespaces()
    {
        var namespaces = new List<string>();
        foreach (var descriptor in _commands.Values.Where(static c => !c.Hidden))
        {
            foreach (var n in new[] { descriptor.Name }.Concat(descriptor.Aliases))
            {
                var parts = n.Split(':');
                for (var i = 1; i < parts.Length; i++)
                {
                    var prefix = string.Join(':', parts.Take(i));
                    if (prefix.Length > 0 && !namespaces.Contains(prefix))
                        namespaces.Add(prefix);
                }
            }
        }
        return namespaces;
    }

    /// <summary>Symfony's <c>findNamespace</c>: the namespace an abbreviation stands for.</summary>
    public string FindNamespace(string @namespace)
    {
        var all = Namespaces();
        var expr = AbbreviationPattern(@namespace);
        var matches = all.Where(n => Regex.IsMatch(n, "^" + expr, RegexOptions.CultureInvariant)).ToList();
        if (matches.Count == 0)
        {
            var message = $"There are no commands defined in the \"{@namespace}\" namespace.";
            var alternatives = FindAlternatives(@namespace, all);
            if (alternatives.Count > 0)
                message += (alternatives.Count == 1 ? "\n\nDid you mean this?\n    " : "\n\nDid you mean one of these?\n    ") + string.Join("\n    ", alternatives);
            throw new CommandNotFoundException(message, alternatives);
        }
        var exact = matches.Contains(@namespace);
        if (matches.Count > 1 && !exact)
            throw new CommandNotFoundException($"The namespace \"{@namespace}\" is ambiguous.\nDid you mean one of these?\n    {string.Join("\n    ", matches)}.", matches);
        return exact ? @namespace : matches[0];
    }

    /// <summary>Symfony's <c>findAlternatives</c>: names within a third of the length in edit distance, or containing the name.</summary>
    internal static List<string> FindAlternatives(string name, IReadOnlyCollection<string> collection)
    {
        const int threshold = 1000;
        var alternatives = new Dictionary<string, int>(StringComparer.Ordinal);
        var collectionParts = collection.Distinct(StringComparer.Ordinal).ToDictionary(static c => c, static c => c.Split(':'), StringComparer.Ordinal);
        var nameParts = name.Split(':');
        for (var i = 0; i < nameParts.Length; i++)
        {
            var subname = nameParts[i];
            foreach (var (collectionName, parts) in collectionParts)
            {
                var exists = alternatives.ContainsKey(collectionName);
                if (i >= parts.Length)
                {
                    if (exists)
                        alternatives[collectionName] += threshold;
                    continue;
                }
                var lev = Levenshtein(subname, parts[i]);
                if (lev <= subname.Length / 3.0 || (subname.Length > 0 && parts[i].Contains(subname, StringComparison.Ordinal)))
                    alternatives[collectionName] = exists ? alternatives[collectionName] + lev : lev;
                else if (exists)
                    alternatives[collectionName] += threshold;
            }
        }
        foreach (var item in collectionParts.Keys)
        {
            var lev = Levenshtein(name, item);
            if (lev <= name.Length / 3.0 || item.Contains(name, StringComparison.Ordinal))
                alternatives[item] = alternatives.TryGetValue(item, out var existing) ? existing - lev : lev;
        }
        return alternatives.Where(static a => a.Value < 2 * threshold).Select(static a => a.Key).Order(NaturalComparer.Instance).ToList();
    }

    /// <summary>PHP's <c>levenshtein</c> over bytes.</summary>
    internal static int Levenshtein(string a, string b)
    {
        var x = Encoding.UTF8.GetBytes(a);
        var y = Encoding.UTF8.GetBytes(b);
        if (x.Length == 0)
            return y.Length;
        if (y.Length == 0)
            return x.Length;
        var previous = new int[y.Length + 1];
        var current = new int[y.Length + 1];
        for (var j = 0; j <= y.Length; j++)
            previous[j] = j;
        for (var i = 0; i < x.Length; i++)
        {
            current[0] = i + 1;
            for (var j = 0; j < y.Length; j++)
            {
                var cost = x[i] == y[j] ? 0 : 1;
                current[j + 1] = Math.Min(Math.Min(previous[j + 1] + 1, current[j] + 1), previous[j] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[y.Length];
    }

    /// <summary>PHP's <c>SORT_NATURAL | SORT_FLAG_CASE</c> comparison.</summary>
    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? a, string? b)
        {
            a ??= "";
            b ??= "";
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
                {
                    var si = i;
                    var sj = j;
                    while (i < a.Length && char.IsAsciiDigit(a[i]))
                        i++;
                    while (j < b.Length && char.IsAsciiDigit(b[j]))
                        j++;
                    var na = decimal.Parse(a.AsSpan(si, i - si), CultureInfo.InvariantCulture);
                    var nb = decimal.Parse(b.AsSpan(sj, j - sj), CultureInfo.InvariantCulture);
                    if (na != nb)
                        return na.CompareTo(nb);
                    continue;
                }
                var ca = char.ToLowerInvariant(a[i]);
                var cb = char.ToLowerInvariant(b[j]);
                if (ca != cb)
                    return ca.CompareTo(cb);
                i++;
                j++;
            }
            return (a.Length - i).CompareTo(b.Length - j);
        }
    }

    // ----- Errors -----

    /// <summary>
    /// Renders a console error as Laravel's exception handler does: an unknown command as an <c>ERROR</c> line with suggestions,
    /// invalid input as Symfony's red block followed by the command's synopsis.
    /// </summary>
    public static void RenderException(Exception exception, ConsoleOutput output, CommandDescriptor? running)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(output);
        if (exception is CommandNotFoundException notFound)
        {
            var components = new ConsoleComponents(output);
            var message = notFound.Message.Split('.')[0];
            if (notFound.Alternatives.Count > 0)
            {
                components.Error(message + ". Did you mean one of these?", Verbosity.Quiet);
                components.BulletList(notFound.Alternatives, Verbosity.Quiet);
                output.WriteLine("", Verbosity.Quiet);
            }
            else
            {
                components.Error(message, Verbosity.Quiet);
            }
            return;
        }

        // Symfony's doRenderThrowable.
        var lines = exception.Message.Split('\n').Select(static l => l.TrimEnd('\r')).ToList();
        var width = lines.Max(static l => TextWidth.Of(l)) + 4;
        var title = $"  [{exception.GetType().Name}]  ";
        var verbose = output.IsVerbose;
        if (verbose || exception.Message.Length == 0)
            width = Math.Max(width, TextWidth.Of(title));
        output.WriteLine("", Verbosity.Quiet);
        if (exception is not (CommandInputException or QuestionException) || verbose)
            output.WriteLine($"<comment>In {exception.GetType().Name}:</comment>", Verbosity.Quiet);
        var empty = $"<error>{new string(' ', width)}</error>";
        output.WriteLine(empty, Verbosity.Quiet);
        if (verbose || exception.Message.Length == 0)
            output.WriteLine($"<error>{title}{new string(' ', Math.Max(0, width - TextWidth.Of(title)))}</error>", Verbosity.Quiet);
        foreach (var line in lines)
            output.WriteLine($"<error>  {OutputFormatter.Escape(line)}  {new string(' ', width - 4 - TextWidth.Of(line))}</error>", Verbosity.Quiet);
        output.WriteLine(empty, Verbosity.Quiet);
        output.WriteLine("", Verbosity.Quiet);
        if (verbose && exception.StackTrace is { } trace)
        {
            output.WriteLine("<comment>Exception trace:</comment>", Verbosity.Quiet);
            output.WriteLine(OutputFormatter.Escape(trace), Verbosity.Quiet);
            output.WriteLine("", Verbosity.Quiet);
        }
        if (running is not null)
        {
            output.WriteLine($"<info>{OutputFormatter.Escape(BuiltInCommands.Synopsis(running, @short: false))}</info>", Verbosity.Quiet);
            output.WriteLine("", Verbosity.Quiet);
        }
    }

    /// <summary>Splits a command line as Symfony's <c>StringInput</c> does: whitespace separates tokens, quotes group them.</summary>
    public static List<string> Tokenize(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }
            inToken = true;
            if (c is '"' or '\'')
            {
                var quote = c;
                i++;
                while (i < commandLine.Length && commandLine[i] != quote)
                {
                    if (commandLine[i] == '\\' && quote == '"' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\')
                        i++;
                    current.Append(commandLine[i]);
                    i++;
                }
                continue;
            }
            current.Append(c);
        }
        if (inToken)
            tokens.Add(current.ToString());
        return tokens;
    }
}
