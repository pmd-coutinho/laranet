using System.Globalization;
using System.Text;

namespace LaraNet.Core.Cli;

/// <summary>Symfony's output verbosity levels.</summary>
public enum Verbosity
{
    /// <summary><c>--silent</c>: nothing at all.</summary>
    Silent = 8,

    /// <summary><c>-q</c>: only errors.</summary>
    Quiet = 16,

    Normal = 32,

    /// <summary><c>-v</c>.</summary>
    Verbose = 64,

    /// <summary><c>-vv</c>.</summary>
    VeryVerbose = 128,

    /// <summary><c>-vvv</c>.</summary>
    Debug = 256,
}

/// <summary>
/// Where a command writes (Laravel's <c>OutputStyle</c> over Symfony's output): text with Symfony's style tags
/// (<c>&lt;info&gt;</c>, <c>&lt;comment&gt;</c>, <c>&lt;question&gt;</c>, <c>&lt;error&gt;</c>,
/// <c>&lt;fg=red;bg=white;options=bold&gt;</c> … <c>&lt;/&gt;</c>), rendered as ANSI colours when
/// <see cref="Decorated"/> and removed otherwise. <c>\&lt;</c> writes a literal <c>&lt;</c>.
/// </summary>
public class ConsoleOutput
{
    private readonly TextWriter _writer;

    /// <summary>An output over <paramref name="writer"/>.</summary>
    public ConsoleOutput(TextWriter writer, Verbosity verbosity = Verbosity.Normal, bool decorated = false, int? width = null)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        Verbosity = verbosity;
        Decorated = decorated;
        Width = width ?? TerminalWidth();
    }

    /// <summary>An output that captures everything, for tests and <c>Artisan.Call</c>.</summary>
    public static ConsoleOutput Buffered(Verbosity verbosity = Verbosity.Normal, int width = 80) => new(new StringWriter(CultureInfo.InvariantCulture), verbosity, decorated: false, width);

    /// <summary>The captured text, when the writer is a <see cref="StringWriter"/>.</summary>
    public string Fetch()
    {
        if (_writer is not StringWriter buffer)
            return "";
        var text = buffer.ToString();
        buffer.GetStringBuilder().Clear();
        return text;
    }

    /// <summary>The writer underneath.</summary>
    public TextWriter Writer => _writer;

    public Verbosity Verbosity { get; set; }

    /// <summary>True to render style tags as ANSI escape codes.</summary>
    public bool Decorated { get; set; }

    /// <summary>The terminal width the components lay text out for (<c>COLUMNS</c>, else 80).</summary>
    public int Width { get; set; }

    /// <summary>Where errors go (standard error for the process console); this output by default.</summary>
    public ConsoleOutput? ErrorOutput { get; set; }

    public bool IsQuiet => Verbosity <= Verbosity.Quiet;
    public bool IsVerbose => Verbosity >= Verbosity.Verbose;
    public bool IsVeryVerbose => Verbosity >= Verbosity.VeryVerbose;
    public bool IsDebug => Verbosity >= Verbosity.Debug;

    /// <summary>The width from <c>COLUMNS</c>, else the console's, else 80 (Symfony's <c>Terminal::getWidth</c>).</summary>
    public static int TerminalWidth()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("COLUMNS"), NumberStyles.None, CultureInfo.InvariantCulture, out var columns) && columns > 0)
            return columns;
        try
        {
            if (!System.Console.IsOutputRedirected && System.Console.WindowWidth > 0)
                return System.Console.WindowWidth;
        }
        catch (IOException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }
        return 80;
    }

    /// <summary>Writes <paramref name="message"/> when the verbosity allows it.</summary>
    public void Write(string message, bool newline = false, Verbosity verbosity = Verbosity.Normal)
    {
        if (verbosity > Verbosity || Verbosity == Verbosity.Silent)
            return;
        var text = Format(message);
        _writer.Write(text);
        Track(text);
        if (newline)
        {
            _writer.Write('\n');
            Track("\n");
        }
        _writer.Flush();
    }

    private string _tail = "";

    /// <summary>The last two characters written (SymfonyStyle's buffered tail), to space blocks and questions.</summary>
    internal string Tail => _tail;

    private int _newLines = 1;

    /// <summary>
    /// How many newlines end what was written so far (Laravel's <c>OutputStyle::newLinesWritten</c>, 1 before anything is
    /// written): components leave <c>max(0, 2 - NewLinesWritten)</c> empty lines above them.
    /// </summary>
    internal int NewLinesWritten => _newLines;

    private void Track(string text)
    {
        if (text.Length == 0)
            return;
        var trailing = 0;
        while (trailing < text.Length && text[text.Length - 1 - trailing] == '\n')
            trailing++;
        _newLines = trailing == text.Length ? _newLines + trailing : trailing;
        _tail = text.Length >= 2 ? text[^2..] : (_tail + text)[^Math.Min(2, _tail.Length + text.Length)..];
    }

    /// <summary>SymfonyStyle's <c>autoPrependBlock</c>: one empty line before a block or question.</summary>
    internal void PrependBlock()
    {
        if (_tail.Length == 0)
        {
            WriteLine();
            return;
        }
        var newlines = _tail.Count(static c => c == '\n');
        for (var i = 0; i < 2 - newlines; i++)
            WriteLine();
    }

    /// <summary>Writes a line.</summary>
    public void WriteLine(string message = "", Verbosity verbosity = Verbosity.Normal) => Write(message, newline: true, verbosity);

    /// <summary>Writes each line.</summary>
    public void WriteLines(IEnumerable<string> messages, Verbosity verbosity = Verbosity.Normal)
    {
        foreach (var message in messages)
            WriteLine(message, verbosity);
    }

    /// <summary>Writes unformatted text (Symfony's <c>OUTPUT_RAW</c>).</summary>
    public void WriteRaw(string text, Verbosity verbosity = Verbosity.Normal)
    {
        if (verbosity > Verbosity || Verbosity == Verbosity.Silent)
            return;
        _writer.Write(text);
        Track(text);
        _writer.Flush();
    }

    /// <summary>Renders the style tags in <paramref name="message"/> for this output.</summary>
    public string Format(string message) => OutputFormatter.Format(message, Decorated);
}

/// <summary>Symfony's <c>OutputFormatter</c>: style tags to ANSI escape codes, or removed.</summary>
internal static class OutputFormatter
{
    private static readonly Dictionary<string, (string? Fg, string? Bg, string[] Options)> NamedStyles = new(StringComparer.Ordinal)
    {
        ["error"] = ("white", "red", []),
        ["info"] = ("green", null, []),
        ["comment"] = ("yellow", null, []),
        ["question"] = ("black", "cyan", []),
        ["warning"] = ("yellow", null, []),
    };

    /// <summary>Escapes <c>&lt;</c> so text is written as is (Symfony's <c>OutputFormatter::escape</c>).</summary>
    public static string Escape(string text) => text.Replace("<", "\\<", StringComparison.Ordinal);

    /// <summary>Removes every style tag (Symfony's <c>Helper::removeDecoration</c>).</summary>
    public static string Strip(string message) => Format(message, decorated: false);

    /// <summary>Formats <paramref name="message"/>.</summary>
    public static string Format(string message, bool decorated)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.IndexOf('<') < 0)
            return message;
        var output = new StringBuilder(message.Length);
        var stack = new List<(string? Fg, string? Bg, string[] Options)>();
        var i = 0;
        while (i < message.Length)
        {
            var c = message[i];
            if (c == '\\' && i + 1 < message.Length && message[i + 1] == '<')
            {
                output.Append('<');
                i += 2;
                continue;
            }
            if (c != '<')
            {
                output.Append(c);
                i++;
                continue;
            }
            var close = message.IndexOf('>', i + 1);
            if (close < 0)
            {
                output.Append(message, i, message.Length - i);
                break;
            }
            var tag = message[(i + 1)..close];
            var closing = tag.StartsWith('/');
            var name = closing ? tag[1..] : tag;
            if (closing && (name.Length == 0 || stack.Count > 0))
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                    if (decorated)
                        output.Append("\u001b[0m").Append(stack.Count > 0 ? Ansi(stack[^1]) : "");
                }
                i = close + 1;
                continue;
            }
            if (!closing && TryStyle(name, out var style))
            {
                stack.Add(style);
                if (decorated)
                    output.Append(Ansi(style));
                i = close + 1;
                continue;
            }
            // Not a style: written as is.
            output.Append('<');
            i++;
        }
        if (decorated && stack.Count > 0)
            output.Append("\u001b[0m");
        return output.ToString();
    }

    private static bool TryStyle(string name, out (string? Fg, string? Bg, string[] Options) style)
    {
        if (NamedStyles.TryGetValue(name, out style))
            return true;
        if (name.Length == 0 || !name.Contains('=') || name.Any(static ch => char.IsWhiteSpace(ch)))
            return false;
        string? fg = null, bg = null;
        var options = new List<string>();
        foreach (var part in name.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2)
                return false;
            switch (pair[0])
            {
                case "fg": fg = pair[1]; break;
                case "bg": bg = pair[1]; break;
                case "options": options.AddRange(pair[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)); break;
                case "href": break;
                default: return false;
            }
        }
        style = (fg, bg, [.. options]);
        return true;
    }

    private static string Ansi((string? Fg, string? Bg, string[] Options) style)
    {
        var codes = new List<string>();
        if (style.Fg is { } fg && Colour(fg, background: false) is { } fgCode)
            codes.Add(fgCode);
        if (style.Bg is { } bg && Colour(bg, background: true) is { } bgCode)
            codes.Add(bgCode);
        foreach (var option in style.Options)
        {
            codes.Add(option switch
            {
                "bold" => "1",
                "underscore" => "4",
                "blink" => "5",
                "reverse" => "7",
                "conceal" => "8",
                _ => "",
            });
        }
        codes.RemoveAll(static c => c.Length == 0);
        return codes.Count == 0 ? "" : "\u001b[" + string.Join(';', codes) + "m";
    }

    private static string? Colour(string name, bool background)
    {
        var offset = background ? 40 : 30;
        var index = name switch
        {
            "black" => 0, "red" => 1, "green" => 2, "yellow" => 3, "blue" => 4, "magenta" => 5, "cyan" => 6, "white" => 7, "default" => 9,
            "gray" => -2, "bright-black" => -2, "bright-red" => -3, "bright-green" => -4, "bright-yellow" => -5, "bright-blue" => -6,
            "bright-magenta" => -7, "bright-cyan" => -8, "bright-white" => -9,
            _ => -1,
        };
        if (index >= 0)
            return (offset + index).ToString(CultureInfo.InvariantCulture);
        if (index <= -2)
            return ((background ? 100 : 90) + (-index - 2)).ToString(CultureInfo.InvariantCulture);
        if (name.Length == 7 && name[0] == '#' && int.TryParse(name.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return $"{(background ? 48 : 38)};2;{(rgb >> 16) & 0xFF};{(rgb >> 8) & 0xFF};{rgb & 0xFF}";
        return null;
    }
}

/// <summary>Display width of text in a terminal: East Asian wide characters count 2, combining marks 0 (Symfony's <c>Helper::width</c>).</summary>
internal static class TextWidth
{
    /// <summary>The width of <paramref name="text"/> without its style tags.</summary>
    public static int Of(string text)
    {
        var width = 0;
        foreach (var rune in text.EnumerateRunes())
            width += Of(rune);
        return width;
    }

    /// <summary>The number of characters (code points), as PHP's <c>mb_strlen</c> counts.</summary>
    public static int Length(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes())
            count++;
        return count;
    }

    private static int Of(Rune rune)
    {
        var value = rune.Value;
        if (value == 0)
            return 0;
        var category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;
        if (value < 32 || value is >= 0x7F and < 0xA0)
            return 0;
        return IsWide(value) ? 2 : 1;
    }

    private static bool IsWide(int c)
        => c is >= 0x1100 and <= 0x115F or 0x2329 or 0x232A
            or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x33FF or >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF
            or >= 0xA000 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE4F
            or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F or >= 0x1F900 and <= 0x1F9FF
            or >= 0x20000 and <= 0x2FFFD or >= 0x30000 and <= 0x3FFFD;
}
