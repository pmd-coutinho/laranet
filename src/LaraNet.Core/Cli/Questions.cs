using System.Globalization;
using System.Text;

namespace LaraNet.Core.Cli;

/// <summary>A question could not be answered: the input ended (<c>Aborted.</c>) or every attempt was invalid.</summary>
public sealed class QuestionException(string message) : Exception(message);

/// <summary>
/// Symfony's <c>SymfonyQuestionHelper</c> as Laravel's <c>OutputStyle</c> uses it: the prompts of <c>Ask</c>, <c>Secret</c>,
/// <c>Confirm</c>, <c>Choice</c> and <c>Anticipate</c>, read from <see cref="Input"/>. When the command is not interactive
/// (<c>--no-interaction</c>) every question returns its default without writing anything, as in Laravel.
/// </summary>
public sealed class ConsoleQuestions(ConsoleOutput output, TextReader input, bool interactive)
{
    /// <summary>The reader answers come from.</summary>
    public TextReader Input => input;

    /// <summary>False under <c>--no-interaction</c>.</summary>
    public bool Interactive => interactive;

    /// <summary>Asks for free text; an empty answer gives <paramref name="default"/>. Answers are trimmed.</summary>
    public string? Ask(string question, string? @default = null, Func<string?, string?>? validator = null, int? attempts = null)
    {
        if (!interactive)
            return @default;
        return Run(question, @default is null ? null : OutputFormatter.Escape(@default), null, attempts, answer =>
        {
            var value = answer.Length > 0 ? answer : @default;
            return validator is null ? value : validator(value);
        });
    }

    /// <summary>Asks for text without echoing it when the console allows (Laravel's <c>secret</c>).</summary>
    public string? Secret(string question, bool fallback = true)
    {
        if (!interactive)
            return null;
        return Run(question, null, null, null, static answer => answer.Length > 0 ? answer : null, hidden: true, hiddenFallback: fallback);
    }

    /// <summary>A yes/no question: an answer starting with <c>y</c> or <c>Y</c> is yes; an empty answer gives <paramref name="default"/>.</summary>
    public bool Confirm(string question, bool @default = false)
    {
        if (!interactive)
            return @default;
        return Run(question + " (yes/no)", @default ? "yes" : "no", null, null, answer =>
        {
            var yes = answer.Length > 0 && (answer[0] is 'y' or 'Y');
            return @default ? answer.Length == 0 || yes : answer.Length > 0 && yes;
        });
    }

    /// <summary>Asks with completion suggestions (Laravel's <c>anticipate</c>); without a terminal it reads a line like <see cref="Ask"/>.</summary>
    public string? Anticipate(string question, IEnumerable<string> choices, string? @default = null)
    {
        ArgumentNullException.ThrowIfNull(choices);
        return Ask(question, @default);
    }

    /// <summary>
    /// A choice from a list: the answer is an index or a value, and the value is returned. <paramref name="default"/> is an index or a
    /// value. With <paramref name="attempts"/> the question gives up after that many invalid answers.
    /// </summary>
    public string Choice(string question, IReadOnlyList<string> choices, object? @default = null, int? attempts = null)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var keyed = new List<KeyValuePair<string, string>>(choices.Count);
        for (var i = 0; i < choices.Count; i++)
            keyed.Add(new(i.ToString(CultureInfo.InvariantCulture), choices[i]));
        return ChoiceCore(question, keyed, assoc: false, Key(@default), attempts, multiple: false)[0];
    }

    /// <summary>A choice from keyed options: the answer is a key or a value, and the key is returned (Symfony's associative choice).</summary>
    public string Choice(string question, IReadOnlyList<KeyValuePair<string, string>> choices, string? @default = null, int? attempts = null)
    {
        ArgumentNullException.ThrowIfNull(choices);
        return ChoiceCore(question, choices, assoc: true, @default, attempts, multiple: false)[0];
    }

    /// <summary>Several choices, separated by commas.</summary>
    public IReadOnlyList<string> Choices(string question, IReadOnlyList<string> choices, object? @default = null, int? attempts = null)
    {
        ArgumentNullException.ThrowIfNull(choices);
        var keyed = new List<KeyValuePair<string, string>>(choices.Count);
        for (var i = 0; i < choices.Count; i++)
            keyed.Add(new(i.ToString(CultureInfo.InvariantCulture), choices[i]));
        return ChoiceCore(question, keyed, assoc: false, Key(@default), attempts, multiple: true);
    }

    private static string? Key(object? value) => value switch
    {
        null => null,
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    private List<string> ChoiceCore(string question, IReadOnlyList<KeyValuePair<string, string>> choices, bool assoc, string? @default, int? attempts, bool multiple)
    {
        string? Lookup(string key)
        {
            foreach (var pair in choices)
            {
                if (pair.Key == key)
                    return pair.Value;
            }
            return null;
        }

        if (!interactive)
        {
            // QuestionHelper::getDefaultAnswer: the value for a default key, for associative choices too.
            if (@default is null)
                return [null!];
            if (!multiple)
                return [Lookup(@default) ?? @default];
            return [.. @default.Split(',').Select(d => Lookup(d.Trim()) ?? d.Trim())];
        }

        string? shownDefault = null;
        if (@default is not null)
        {
            shownDefault = multiple
                ? string.Join(", ", @default.Split(',').Select(d => Lookup(d.Trim()) ?? d.Trim()))
                : Lookup(@default) ?? @default;
            shownDefault = OutputFormatter.Escape(shownDefault);
        }

        var keyWidth = choices.Count == 0 ? 0 : choices.Max(static c => TextWidth.Of(c.Key));
        var lines = choices.Select(c => $"  [<comment>{c.Key}{new string(' ', keyWidth - TextWidth.Of(c.Key))}</comment>] {c.Value}").ToList();

        return Run(question, shownDefault, lines, attempts, answer =>
        {
            var selected = answer.Length > 0 ? answer : @default ?? "";
            string[] parts;
            if (multiple)
            {
                if (!IsCommaList(selected))
                    throw new QuestionException($"Value \"{selected}\" is invalid");
                parts = [.. selected.Split(',').Select(static p => p.Trim())];
            }
            else
            {
                parts = [selected.Trim()];
            }

            var results = new List<string>(parts.Length);
            foreach (var value in parts)
            {
                var matches = choices.Where(c => c.Value == value).Select(static c => c.Key).ToList();
                if (matches.Count > 1)
                    throw new QuestionException($"The provided answer is ambiguous. Value should be one of \"{string.Join("\" or \"", matches)}\".");
                string? result = matches.Count == 1 ? matches[0] : null;
                if (!assoc)
                    result = result is not null ? Lookup(result) : Lookup(value);
                else if (result is null && Lookup(value) is not null)
                    result = value;
                if (result is null)
                    throw new QuestionException($"Value \"{value}\" is invalid");
                results.Add(result);
            }
            return results;
        });
    }

    private static bool IsCommaList(string text)
    {
        // /^[^,]+(?:,[^,]+)*$/
        if (text.Length == 0)
            return false;
        foreach (var part in text.Split(','))
        {
            if (part.Length == 0)
                return false;
        }
        return true;
    }

    private T Run<T>(string question, string? shownDefault, List<string>? choiceLines, int? attempts, Func<string, T> validate, bool hidden = false, bool hiddenFallback = true)
    {
        Exception? error = null;
        var remaining = attempts;
        while (remaining is null || remaining-- > 0)
        {
            if (error is not null)
            {
                // SymfonyQuestionHelper::writeError: a new line, then an error block.
                output.WriteLine();
                ErrorBlock(error.Message);
            }
            output.PrependBlock();
            var text = shownDefault is null
                ? $" <info>{question}</info>:"
                : $" <info>{question}</info> [<comment>{shownDefault}</comment>]:";
            output.WriteLine(text);
            if (choiceLines is not null)
                output.WriteLines(choiceLines);
            output.Write(" > ");
            var answer = Read(hidden, hiddenFallback);
            try
            {
                var value = validate(answer);
                output.WriteLine();
                return value;
            }
            catch (QuestionException e) when (e.Message != "Aborted.")
            {
                error = e;
            }
        }
        throw error!;
    }

    private string Read(bool hidden, bool hiddenFallback)
    {
        string? line;
        if (hidden && ReferenceEquals(input, System.Console.In) && !System.Console.IsInputRedirected)
        {
            var buffer = new StringBuilder();
            while (true)
            {
                var key = System.Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                    break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (buffer.Length > 0)
                        buffer.Length--;
                    continue;
                }
                buffer.Append(key.KeyChar);
            }
            System.Console.Out.WriteLine();
            line = buffer.ToString();
        }
        else
        {
            if (hidden && !hiddenFallback)
                throw new QuestionException("Unable to hide the response.");
            line = input.ReadLine();
        }
        if (line is null)
            throw new QuestionException("Aborted.");
        return line.Trim(' ', '\t', '\n', '\r', '\0', '\x0B');
    }

    /// <summary>SymfonyStyle's <c>error()</c> block: <c> [ERROR] message</c>, padded to the line length.</summary>
    internal void ErrorBlock(string message) => Block(message, "ERROR", "fg=white;bg=red", " ");

    /// <summary>SymfonyStyle's <c>block()</c> for a single type and prefix, without decoration padding lines.</summary>
    internal void Block(string message, string? type, string? style, string prefix = " ", bool padding = true)
    {
        output.PrependBlock();
        var lineLength = Math.Min(output.Width, 120);
        var typePrefix = type is null ? "" : $"[{type}] ";
        var indent = TextWidth.Of(typePrefix);
        var width = lineLength - TextWidth.Of(prefix) - indent;
        var lines = new List<string>();
        foreach (var raw in message.Split('\n'))
        {
            foreach (var wrapped in Wrap(OutputFormatter.Escape(raw), width))
                lines.Add(wrapped);
        }
        if (padding && output.Decorated)
        {
            lines.Insert(0, "");
            lines.Add("");
        }
        var first = true;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var isPaddingLine = padding && output.Decorated && (i == 0 || i == lines.Count - 1);
            if (!isPaddingLine && type is not null)
            {
                line = (first ? typePrefix : new string(' ', indent)) + line;
                first = false;
            }
            line = prefix + line;
            line += new string(' ', Math.Max(lineLength - TextWidth.Of(OutputFormatter.Strip(line)), 0));
            if (style is not null)
                line = $"<{style}>{line}</>";
            output.WriteLine(line);
        }
        output.WriteLine();
    }

    private static IEnumerable<string> Wrap(string text, int width)
    {
        if (width <= 0 || TextWidth.Of(text) <= width)
        {
            yield return text;
            yield break;
        }
        var line = new StringBuilder();
        foreach (var word in text.Split(' '))
        {
            if (line.Length > 0 && TextWidth.Of(line.ToString()) + 1 + TextWidth.Of(word) > width)
            {
                yield return line.ToString();
                line.Clear();
            }
            if (line.Length > 0)
                line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0)
            yield return line.ToString();
    }
}
