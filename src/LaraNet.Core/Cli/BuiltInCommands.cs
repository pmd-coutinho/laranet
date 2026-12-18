using System.Text;
using System.Text.Json;

namespace LaraNet.Core.Cli;

/// <summary><c>list</c> and <c>help</c>, rendered as Symfony's <c>TextDescriptor</c> renders them.</summary>
internal static class BuiltInCommands
{
    /// <summary>The <c>list</c> command.</summary>
    public static CommandDescriptor List() => CommandDescriptor.Parse(
        "list {namespace? : The namespace name} {--raw : To output raw command list} {--format=txt : The output format (txt, json)} {--short : To skip describing commands' arguments}",
        static _ => new ListCommand(), "List commands");

    /// <summary>The <c>help</c> command.</summary>
    public static CommandDescriptor Help() => CommandDescriptor.Parse(
        "help {command_name=help : The command name} {--format=txt : The output format (txt, json)} {--raw : To output raw command help}",
        static _ => new HelpCommand(), "Display help for a command");

    private sealed class ListCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            var artisan = Context.Artisan;
            var ns = Argument("namespace");
            if (ns is not null)
                ns = artisan.FindNamespace(ns);
            var format = Option("format") ?? "txt";
            if (format == "json")
            {
                Output.WriteRaw(Json(artisan, ns) + "\n");
                return Task.FromResult(Success);
            }
            if (format != "txt")
                throw new CommandInputException($"Unsupported format \"{format}\".");
            if (Flag("raw"))
            {
                var commands = Visible(artisan, ns).ToList();
                var width = ColumnWidth(commands.SelectMany(static c => c.Aliases.Prepend(c.Name)));
                var text = new StringBuilder();
                foreach (var c in commands)
                    text.Append(c.Name.PadRight(width)).Append(' ').Append(c.Description).Append('\n');
                Output.WriteRaw(text.ToString());
                return Task.FromResult(Success);
            }
            Output.Write(DescribeApplication(artisan, ns));
            return Task.FromResult(Success);
        }
    }

    private sealed class HelpCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            var descriptor = Context.Artisan.Find(Argument("command_name") ?? "help");
            if (Option("format") == "json")
            {
                Output.WriteRaw(JsonCommand(descriptor) + "\n");
                return Task.FromResult(Success);
            }
            var text = DescribeCommand(descriptor);
            Output.Write(Flag("raw") ? OutputFormatter.Strip(text) : text);
            return Task.FromResult(Success);
        }
    }

    private static IEnumerable<CommandDescriptor> Visible(Artisan artisan, string? ns)
        => artisan.Commands.Values.Where(c => !c.Hidden && (ns is null || Namespace(c.Name) == ns || c.Name.StartsWith(ns + ":", StringComparison.Ordinal)))
            .OrderBy(static c => c.Name, StringComparer.Ordinal);

    private static string Namespace(string name)
    {
        var colon = name.IndexOf(':');
        return colon < 0 ? "_global" : name[..colon];
    }

    private static int ColumnWidth(IEnumerable<string> names)
    {
        var max = names.Select(static n => TextWidth.Of(n)).DefaultIfEmpty(-2).Max();
        return max + 2;
    }

    /// <summary>The text <c>list</c> writes, style tags included.</summary>
    public static string DescribeApplication(Artisan artisan, string? ns = null)
    {
        ArgumentNullException.ThrowIfNull(artisan);
        var text = new StringBuilder();
        text.Append(artisan.LongVersion()).Append("\n\n");
        text.Append("<comment>Usage:</comment>\n");
        text.Append("  command [options] [arguments]\n\n");
        text.Append(DescribeDefinition([], CommandDefinition.DefaultOptions));
        text.Append("\n\n");

        var groups = Visible(artisan, ns)
            .GroupBy(static c => Namespace(c.Name))
            .OrderBy(static g => g.Key == "_global" ? 0 : 1)
            .ThenBy(static g => g.Key, StringComparer.Ordinal)
            .ToList();
        var width = ColumnWidth(groups.SelectMany(static g => g.Select(static c => c.Name)));
        text.Append(ns is null ? "<comment>Available commands:</comment>" : $"<comment>Available commands for the \"{ns}\" namespace:</comment>");
        foreach (var group in groups)
        {
            if (ns is null && group.Key != "_global")
                text.Append("\n <comment>").Append(group.Key).Append("</comment>");
            foreach (var c in group)
            {
                var aliases = c.Aliases.Count > 0 ? "[" + string.Join('|', c.Aliases) + "] " : "";
                text.Append("\n  <info>").Append(c.Name).Append("</info>").Append(' ', Math.Max(0, width - TextWidth.Of(c.Name)))
                    .Append(aliases).Append(c.Description);
            }
        }
        text.Append('\n');
        return text.ToString();
    }

    /// <summary>The text <c>help</c> writes for a command, style tags included.</summary>
    public static string DescribeCommand(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var text = new StringBuilder();
        if (command.Description.Length > 0)
            text.Append("<comment>Description:</comment>\n  ").Append(command.Description).Append("\n\n");
        text.Append("<comment>Usage:</comment>");
        foreach (var usage in command.Aliases.Prepend(Synopsis(command, @short: true)))
            text.Append("\n  ").Append(OutputFormatter.Escape(usage));
        text.Append('\n');
        var definition = command.Definition;
        if (definition.Options.Count > 0 || definition.Arguments.Count > 0)
        {
            text.Append('\n');
            text.Append(DescribeDefinition(definition.Arguments, definition.Options));
            text.Append('\n');
        }
        if (command.Help.Length > 0 && command.Help != command.Description)
        {
            text.Append("\n<comment>Help:</comment>\n  ").Append(command.Help.Replace("\n", "\n  ", StringComparison.Ordinal)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>Symfony's <c>getSynopsis</c>: <c>name [options] [--] &lt;arg&gt;</c>, or every option spelled out.</summary>
    public static string Synopsis(CommandDescriptor command, bool @short)
    {
        ArgumentNullException.ThrowIfNull(command);
        var definition = command.Definition;
        var elements = new List<string>();
        var options = Displayed(definition.Options).ToList();
        if (@short && options.Count > 0)
            elements.Add("[options]");
        else if (!@short)
        {
            foreach (var (option, negatable) in options)
            {
                var value = option.AcceptsValue ? $" {(option.ValueRequired ? "" : "[")}{option.Name.ToUpperInvariant()}{(option.ValueRequired ? "" : "]")}" : "";
                var shortcut = option.Shortcut is null ? "" : $"-{option.Shortcut}|";
                var negation = negatable ? $"|--no-{option.Name}" : "";
                elements.Add($"[{shortcut}--{option.Name}{value}{negation}]");
            }
        }
        if (elements.Count > 0 && definition.Arguments.Count > 0)
            elements.Add("[--]");
        var tail = "";
        foreach (var argument in definition.Arguments)
        {
            var element = "<" + argument.Name + ">";
            if (argument.IsArray)
                element += "...";
            if (!argument.Required)
            {
                element = "[" + element;
                tail += "]";
            }
            elements.Add(element);
        }
        return (command.Name + " " + string.Join(' ', elements) + tail).Trim();
    }

    /// <summary>The options as Symfony shows them: <c>--ansi</c> and <c>--no-ansi</c> are one negatable option.</summary>
    private static IEnumerable<(CommandOption Option, bool Negatable)> Displayed(IReadOnlyList<CommandOption> options)
    {
        var names = options.Select(static o => o.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (option.Name.StartsWith("no-", StringComparison.Ordinal) && !option.AcceptsValue && names.Contains(option.Name[3..]))
                continue;
            yield return (option, !option.AcceptsValue && names.Contains("no-" + option.Name));
        }
    }

    private static string DescribeDefinition(IReadOnlyList<CommandArgument> arguments, IReadOnlyList<CommandOption> options)
    {
        var text = new StringBuilder();
        var displayed = Displayed(options).ToList();
        var total = OptionsWidth(displayed);
        foreach (var argument in arguments)
            total = Math.Max(total, TextWidth.Of(argument.Name));
        if (arguments.Count > 0)
        {
            text.Append("<comment>Arguments:</comment>\n");
            foreach (var argument in arguments)
            {
                var @default = argument.IsArray
                    ? argument.Defaults is { Count: > 0 } list ? $"<comment> [default: {FormatDefault(list)}]</comment>" : ""
                    : argument.Default is { } d ? $"<comment> [default: {FormatDefault(d)}]</comment>" : "";
                text.Append("  <info>").Append(argument.Name).Append("</info>  ").Append(' ', total - argument.Name.Length)
                    .Append(Indent(argument.Description, total)).Append(@default).Append('\n');
            }
        }
        if (arguments.Count > 0 && displayed.Count > 0)
            text.Append('\n');
        if (displayed.Count > 0)
        {
            text.Append("<comment>Options:</comment>");
            foreach (var (option, negatable) in displayed.Where(static o => (o.Option.Shortcut?.Length ?? 0) <= 1).Concat(displayed.Where(static o => (o.Option.Shortcut?.Length ?? 0) > 1)))
            {
                text.Append('\n');
                var @default = !option.AcceptsValue ? ""
                    : option.IsArray ? option.Defaults is { Count: > 0 } list ? $"<comment> [default: {FormatDefault(list)}]</comment>" : ""
                    : option.Default is { } d ? $"<comment> [default: {FormatDefault(d)}]</comment>" : "";
                var value = option.AcceptsValue ? (option.ValueRequired ? "=" + option.Name.ToUpperInvariant() : "[=" + option.Name.ToUpperInvariant() + "]") : "";
                var synopsis = (option.Shortcut is null ? "    " : $"-{option.Shortcut}, ")
                    + (negatable ? $"--{option.Name}|--no-{option.Name}" : $"--{option.Name}{value}");
                text.Append("  <info>").Append(synopsis).Append("</info>  ").Append(' ', Math.Max(0, total - TextWidth.Of(synopsis)))
                    .Append(Indent(option.Description, total)).Append(@default)
                    .Append(option.IsArray ? "<comment> (multiple values allowed)</comment>" : "");
            }
        }
        return text.ToString();
    }

    private static string Indent(string description, int total)
        => System.Text.RegularExpressions.Regex.Replace(description, @"\s*[\r\n]\s*", "\n" + new string(' ', total + 4));

    private static int OptionsWidth(IEnumerable<(CommandOption Option, bool Negatable)> options)
    {
        var total = 0;
        foreach (var (option, negatable) in options)
        {
            var length = 1 + Math.Max(TextWidth.Of(option.Shortcut ?? ""), 1) + 4 + TextWidth.Of(option.Name);
            if (negatable)
                length += 6 + TextWidth.Of(option.Name);
            else if (option.AcceptsValue)
                length += 1 + TextWidth.Of(option.Name) + (option.ValueRequired ? 0 : 2);
            total = Math.Max(total, length);
        }
        return total;
    }

    private static string FormatDefault(object value)
    {
        var json = value switch
        {
            string s => JsonString(OutputFormatter.Escape(s)),
            IEnumerable<string> list => "[" + string.Join(',', list.Select(static s => JsonString(OutputFormatter.Escape(s)))) + "]",
            _ => value.ToString() ?? "",
        };
        return json.Replace("\\\\", "\\", StringComparison.Ordinal);
    }

    // json_encode with JSON_UNESCAPED_SLASHES | JSON_UNESCAPED_UNICODE.
    private static string JsonString(string text)
    {
        var builder = new StringBuilder("\"");
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        builder.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    else
                        builder.Append(c);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    private static string Json(Artisan artisan, string? ns)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("application");
            writer.WriteString("name", artisan.ApplicationName);
            writer.WriteString("version", artisan.Version);
            writer.WriteEndObject();
            writer.WriteStartArray("commands");
            foreach (var c in Visible(artisan, ns))
                WriteCommand(writer, c);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string JsonCommand(CommandDescriptor command)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteCommand(writer, command);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCommand(Utf8JsonWriter writer, CommandDescriptor command)
    {
        writer.WriteStartObject();
        writer.WriteString("name", command.Name);
        writer.WriteStartArray("usage");
        writer.WriteStringValue(Synopsis(command, @short: false));
        foreach (var alias in command.Aliases)
            writer.WriteStringValue(alias);
        writer.WriteEndArray();
        writer.WriteString("description", command.Description);
        writer.WriteString("help", command.Help);
        writer.WriteBoolean("hidden", command.Hidden);
        writer.WriteStartObject("definition");
        writer.WriteStartObject("arguments");
        foreach (var argument in command.Definition.Arguments)
        {
            writer.WriteStartObject(argument.Name);
            writer.WriteString("name", argument.Name);
            writer.WriteBoolean("is_required", argument.Required);
            writer.WriteBoolean("is_array", argument.IsArray);
            writer.WriteString("description", argument.Description);
            writer.WritePropertyName("default");
            WriteDefault(writer, argument.IsArray ? argument.Defaults : argument.Default);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteStartObject("options");
        foreach (var option in command.Definition.Options)
        {
            writer.WriteStartObject(option.Name);
            writer.WriteString("name", "--" + option.Name);
            writer.WriteString("shortcut", option.Shortcut is null ? "" : "-" + option.Shortcut.Replace("|", "|-", StringComparison.Ordinal));
            writer.WriteBoolean("accept_value", option.AcceptsValue);
            writer.WriteBoolean("is_value_required", option.ValueRequired);
            writer.WriteBoolean("is_multiple", option.IsArray);
            writer.WriteString("description", option.Description);
            writer.WritePropertyName("default");
            WriteDefault(writer, !option.AcceptsValue ? false : option.IsArray ? option.Defaults : option.Default);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteDefault(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case string s: writer.WriteStringValue(s); break;
            case IEnumerable<string> list:
                writer.WriteStartArray();
                foreach (var item in list)
                    writer.WriteStringValue(item);
                writer.WriteEndArray();
                break;
            default: writer.WriteStringValue(value.ToString()); break;
        }
    }
}
