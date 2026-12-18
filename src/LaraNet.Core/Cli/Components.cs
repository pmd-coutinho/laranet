using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Cli;

/// <summary>
/// Laravel's console components (<c>$this-&gt;components</c>): the boxed <c>INFO</c>/<c>ERROR</c>/<c>WARN</c>/<c>SUCCESS</c>
/// lines, <c>Alert</c>, <c>TwoColumnDetail</c>, <c>BulletList</c>, <c>Line</c> and <c>Task</c>, laid out as Laravel
/// lays them out for a terminal of <see cref="ConsoleOutput.Width"/> columns.
/// </summary>
public sealed partial class ConsoleComponents(ConsoleOutput output)
{
    private static readonly Dictionary<string, (string Bg, string Fg)> Styles = new(StringComparer.Ordinal)
    {
        ["info"] = ("blue", "white"),
        ["success"] = ("green", "white"),
        ["warn"] = ("yellow", "black"),
        ["error"] = ("red", "white"),
    };

    /// <summary>The output written to.</summary>
    public ConsoleOutput Output => output;

    /// <summary><c>INFO  message.</c></summary>
    public void Info(string message, Verbosity verbosity = Verbosity.Normal) => Line("info", message, verbosity);

    /// <summary><c>SUCCESS  message.</c></summary>
    public void Success(string message, Verbosity verbosity = Verbosity.Normal) => Line("success", message, verbosity);

    /// <summary><c>WARN  message.</c></summary>
    public void Warn(string message, Verbosity verbosity = Verbosity.Normal) => Line("warn", message, verbosity);

    /// <summary><c>ERROR  message.</c></summary>
    public void Error(string message, Verbosity verbosity = Verbosity.Normal) => Line("error", message, verbosity);

    /// <summary>A line with a coloured label (<c>info</c>, <c>success</c>, <c>warn</c> or <c>error</c>), Laravel's <c>components-&gt;line()</c>.</summary>
    public void Line(string style, string message, Verbosity verbosity = Verbosity.Normal)
    {
        var (bg, fg) = Styles.TryGetValue(style, out var colours) ? colours : ("gray", "white");
        message = EnsurePunctuation(HighlightDynamicContent(message));
        // Laravel's Line component: margin-top max(0, 2 - newLinesWritten), so blocks in a row share one empty line.
        for (var i = output.NewLinesWritten; i < 2; i++)
            output.WriteLine("", verbosity);
        output.WriteLine($"  <bg={bg};fg={fg};options=bold> {style.ToUpperInvariant()} </> {message}  ", verbosity);
        output.WriteLine("", verbosity);
    }

    /// <summary>A full-width block with the message in capitals, centred.</summary>
    public void Alert(string message, Verbosity verbosity = Verbosity.Normal)
    {
        var text = EnsurePunctuation(HighlightDynamicContent(message)).ToUpperInvariant();
        var width = output.Width;
        var length = TextWidth.Of(OutputFormatter.Strip(text));
        var left = Math.Max(0, (width - length) / 2);
        var right = Math.Max(0, width - length - left);
        output.WriteLine("", verbosity);
        output.WriteLine($"<bg=yellow;fg=black>{new string(' ', width)}</>", verbosity);
        output.WriteLine($"<bg=yellow;fg=black;options=bold>{new string(' ', left)}{text}{new string(' ', right)}</>", verbosity);
        output.WriteLine($"<bg=yellow;fg=black>{new string(' ', width)}</>", verbosity);
    }

    /// <summary><c>  first ........ second  </c>, filling the terminal width.</summary>
    public void TwoColumnDetail(string first, string? second = null, Verbosity verbosity = Verbosity.Normal)
    {
        first = HighlightDynamicContent(first);
        second = second is null ? null : HighlightDynamicContent(second);
        var used = TextWidth.Of(OutputFormatter.Strip(first)) + (second is null ? 0 : TextWidth.Of(OutputFormatter.Strip(second)));
        var dots = Math.Max(0, output.Width - used - 6);
        var middle = second is null ? "" : $" <fg=gray>{new string('.', dots)}</> {second}";
        if (second is null)
            output.WriteLine($"  {first}  ", verbosity);
        else
            output.WriteLine($"  {first}{middle}  ", verbosity);
    }

    /// <summary>Each element on its own <c>⇂ </c> line.</summary>
    public void BulletList(IEnumerable<string> elements, Verbosity verbosity = Verbosity.Normal)
    {
        foreach (var element in elements)
            output.WriteLine($"  <fg=gray>⇂</> {HighlightDynamicContent(element)}  ", verbosity);
    }

    /// <summary>
    /// <c>  description ........ 1.23ms DONE</c>: runs <paramref name="task"/> and reports how long it took. A task that returns
    /// <see cref="TaskResult.Failure"/> or throws prints <c>FAIL</c> (the exception is rethrown); one that returns
    /// <see cref="TaskResult.Skipped"/> prints <c>SKIPPED</c>.
    /// </summary>
    public async Task<TaskResult> TaskAsync(string description, Func<Task<TaskResult>>? task = null, Verbosity verbosity = Verbosity.Normal)
    {
        description = EnsureNoPunctuation(HighlightDynamicContent(description));
        var descriptionWidth = TextWidth.Length(OutputFormatter.Strip(description));
        output.Write($"  {description} ", false, verbosity);
        var started = Stopwatch.GetTimestamp();
        var result = TaskResult.Failure;
        try
        {
            result = task is null ? TaskResult.Success : await task().ConfigureAwait(false);
        }
        finally
        {
            var runTime = task is null ? "" : " " + RunTimeForHumans(Stopwatch.GetElapsedTime(started));
            var width = Math.Min(output.Width, 150);
            var dots = Math.Max(width - descriptionWidth - TextWidth.Length(runTime) - 10, 0);
            output.Write(new string('.', dots).Replace(".", "<fg=gray>.</>", StringComparison.Ordinal), false, verbosity);
            output.Write($"<fg=gray>{runTime}</>", false, verbosity);
            output.WriteLine(result switch
            {
                TaskResult.Failure => " <fg=red;options=bold>FAIL</>",
                TaskResult.Skipped => " <fg=yellow;options=bold>SKIPPED</>",
                _ => " <fg=green;options=bold>DONE</>",
            }, verbosity);
        }
        return result;
    }

    /// <summary>
    /// Runs a synchronous task. As in Laravel 12, whose task component prints <c>FAIL</c> only for
    /// <c>TaskResult::Failure</c>, a task returning <see langword="false"/> still prints <c>DONE</c>; return
    /// <see cref="TaskResult.Failure"/> from <see cref="TaskAsync"/> to report a failure.
    /// </summary>
    public Task<TaskResult> Task(string description, Func<bool>? task = null, Verbosity verbosity = Verbosity.Normal)
        => TaskAsync(description, task is null ? null : () => { task(); return System.Threading.Tasks.Task.FromResult(TaskResult.Success); }, verbosity);

    /// <summary>Laravel's <c>runTimeForHumans</c>: <c>0.42ms</c>, <c>12s</c>, …</summary>
    public static string RunTimeForHumans(TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        if (ms < 1000)
            return ms.ToString("0.00", CultureInfo.InvariantCulture) + "ms";
        var seconds = ms / 1000;
        return seconds < 60 ? seconds.ToString("0.##", CultureInfo.InvariantCulture) + "s" : TimeSpan.FromSeconds(Math.Round(seconds)).ToString(@"m\m\ s\s", CultureInfo.InvariantCulture);
    }

    // Mutators\EnsureDynamicContentIsHighlighted: [text] becomes [<fg=…;options=bold>text</>].
    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex Brackets();

    private static string HighlightDynamicContent(string text) => Brackets().Replace(text, "[<options=bold>$1</>]");

    // Mutators\EnsurePunctuation: a period unless the text ends with . ? ! or :.
    private static string EnsurePunctuation(string text)
    {
        var plain = OutputFormatter.Strip(text);
        return plain.Length == 0 || plain[^1] is '.' or '?' or '!' or ':' ? text : text + ".";
    }

    // Mutators\EnsureNoPunctuation: removes one trailing period, question or exclamation mark.
    private static string EnsureNoPunctuation(string text) => text.Length > 0 && text[^1] is '.' or '?' or '!' ? text[..^1] : text;
}

/// <summary>What a <see cref="ConsoleComponents.TaskAsync"/> task reports.</summary>
public enum TaskResult
{
    Success = 0,
    Failure = 1,
    Skipped = 2,
}

/// <summary>A table style, as Symfony's <c>TableStyle</c>.</summary>
public sealed record TableStyle(
    string HorizontalOutside,
    string HorizontalInside,
    string VerticalOutside,
    string VerticalInside,
    string Cross,
    string TopLeft,
    string TopMid,
    string TopRight,
    string MidRight,
    string BottomRight,
    string BottomMid,
    string BottomLeft,
    string MidLeft,
    string TopLeftBottom,
    string TopMidBottom,
    string TopRightBottom,
    string CellRowFormat = " {0} ",
    string CellHeaderFormat = "<info>{0}</info>")
{
    private static TableStyle Uniform(string horizontal, string vertical, string crossing, string rowFormat = " {0} ", string headerFormat = "<info>{0}</info>")
        => new(horizontal, horizontal, vertical, vertical, crossing, crossing, crossing, crossing, crossing, crossing, crossing, crossing, crossing, crossing, crossing, crossing, rowFormat, headerFormat);

    /// <summary>The built-in styles: <c>default</c>, <c>borderless</c>, <c>compact</c>, <c>symfony-style-guide</c>, <c>box</c> and <c>box-double</c>.</summary>
    public static TableStyle Named(string name) => name switch
    {
        "default" => Uniform("-", "|", "+"),
        "borderless" => Uniform("=", " ", " "),
        "compact" => Uniform("", "", "", "{0} "),
        "symfony-style-guide" => Uniform("-", " ", " ", " {0} ", "{0}"),
        "box" => new("─", "─", "│", "│", "┼", "┌", "┬", "┐", "┤", "┘", "┴", "└", "├", "├", "┼", "┤"),
        "box-double" => new("═", "─", "║", "│", "┼", "╔", "╤", "╗", "╢", "╝", "╧", "╚", "╟", "╠", "╪", "╣"),
        _ => throw new ArgumentException($"Style \"{name}\" is not defined.", nameof(name)),
    };
}

/// <summary>Symfony's table helper, as Laravel's <c>$this-&gt;table()</c> renders it.</summary>
public static class TableRenderer
{
    /// <summary>Renders <paramref name="headers"/> and <paramref name="rows"/> with <paramref name="style"/>.</summary>
    public static void Render(ConsoleOutput output, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<object?>> rows, TableStyle style)
    {
        ArgumentNullException.ThrowIfNull(output);
        var body = rows.Select(static r => r.Select(Cell).ToList()).ToList();
        var columns = Math.Max(headers.Count, body.Count == 0 ? 0 : body.Max(static r => r.Count));
        if (columns == 0)
            return;
        var headerCells = headers.Select(static h => h).ToList();
        var widths = new int[columns];
        void Measure(IReadOnlyList<string> row)
        {
            for (var c = 0; c < row.Count; c++)
                foreach (var line in row[c].Split('\n'))
                    widths[c] = Math.Max(widths[c], TextWidth.Of(OutputFormatter.Strip(line)));
        }
        if (headerCells.Count > 0)
            Measure(headerCells);
        foreach (var row in body)
            Measure(row);

        var lines = new List<string>();
        var hasBorders = style.HorizontalOutside.Length > 0 || style.HorizontalInside.Length > 0 || style.Cross.Length > 0;
        var padding = string.Format(CultureInfo.InvariantCulture, style.CellRowFormat, "").Length;
        string Separator(string left, string mid, string right, string horizontal)
        {
            var line = new StringBuilder(left);
            for (var c = 0; c < columns; c++)
            {
                if (c > 0)
                    line.Append(mid);
                line.Append(Repeat(horizontal, widths[c] + padding));
            }
            return line.Append(right).ToString();
        }
        void AddRow(IReadOnlyList<string> row, string format)
        {
            var split = Enumerable.Range(0, columns).Select(c => (c < row.Count ? row[c] : "").Split('\n')).ToList();
            var height = split.Max(static s => s.Length);
            for (var l = 0; l < height; l++)
            {
                var line = new StringBuilder(style.VerticalOutside);
                for (var c = 0; c < columns; c++)
                {
                    if (c > 0)
                        line.Append(style.VerticalInside);
                    var text = l < split[c].Length ? split[c][l] : "";
                    var pad = widths[c] - TextWidth.Of(OutputFormatter.Strip(text));
                    var cell = string.Format(CultureInfo.InvariantCulture, style.CellRowFormat, text + new string(' ', Math.Max(0, pad)));
                    line.Append(format == style.CellRowFormat ? cell : string.Format(CultureInfo.InvariantCulture, format, cell));
                }
                lines.Add(line.Append(style.VerticalOutside).ToString());
            }
        }

        if (hasBorders)
            lines.Add(Separator(style.TopLeft, style.TopMid, style.TopRight, style.HorizontalOutside));
        if (headerCells.Count > 0)
        {
            AddRow(headerCells, style.CellHeaderFormat);
            // Symfony draws the header separator before the first body row, so a table without rows has only its bottom border.
            if (hasBorders && body.Count > 0)
                lines.Add(Separator(style.TopLeftBottom, style.TopMidBottom, style.TopRightBottom, style.HorizontalOutside));
        }
        foreach (var row in body)
            AddRow(row, style.CellRowFormat);
        if (hasBorders)
            lines.Add(Separator(style.BottomLeft, style.BottomMid, style.BottomRight, style.HorizontalOutside));
        output.WriteLines(lines);
    }

    private static string Repeat(string text, int count) => count <= 0 || text.Length == 0 ? "" : string.Concat(Enumerable.Repeat(text, count));

    private static string Cell(object? value) => value switch
    {
        null => "",
        bool b => b ? "1" : "",
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
