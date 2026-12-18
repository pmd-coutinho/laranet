using System.Globalization;
using System.Text;

namespace LaraNet.Core.Cli;

/// <summary>
/// Symfony's progress bar as Laravel's <c>OutputStyle::createProgressBar</c> configures it (<c>▓</c> done, <c>░</c>
/// to do). On a decorated (ANSI) output it redraws in place; otherwise each redraw is a new line, as Symfony does. It
/// redraws at most every 1/25 s, on every tenth of the way (every step for fewer than ten), at least once a second,
/// and always on the last step.
/// </summary>
public sealed class ProgressBar
{
    private readonly ConsoleOutput _output;
    private readonly TimeProvider _time;
    private int? _max;
    private int _step;
    private double _percent;
    private int _stepWidth;
    private string? _format;
    private string? _previousMessage;
    private long _lastWriteTimestamp;
    private bool _hasWritten;
    private int _writeCount;
    private int? _lastDrawnStep;
    private int? _lastDrawnMax;
    private bool _maxInferred;
    private DateTimeOffset _startTime;

    /// <summary>A bar of <paramref name="max"/> steps (0: unknown) on <paramref name="output"/>.</summary>
    public ProgressBar(ConsoleOutput output, int max = 0, TimeProvider? time = null)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _time = time ?? TimeProvider.System;
        Overwrite = output.Decorated;
        SetMaxSteps(max);
        _startTime = _time.GetUtcNow();
    }

    /// <summary>The characters: Laravel's on every platform but Windows.</summary>
    public string BarCharacter { get; set; } = "▓";

    public string EmptyBarCharacter { get; set; } = "░";

    public string ProgressCharacter { get; set; } = "";

    public int BarWidth { get; set; } = 28;

    /// <summary>Redraw in place (ANSI) instead of on new lines.</summary>
    public bool Overwrite { get; set; }

    /// <summary>Minimum seconds between redraws (Symfony's default 1/25).</summary>
    public double MinSecondsBetweenRedraws { get; set; } = 1.0 / 25;

    /// <summary>Maximum seconds between redraws (Symfony's default 1).</summary>
    public double MaxSecondsBetweenRedraws { get; set; } = 1;

    /// <summary>A custom format with <c>%current%</c>, <c>%max%</c>, <c>%bar%</c>, <c>%percent%</c>, <c>%elapsed%</c> and <c>%message%</c>.</summary>
    public string? Format { get; set; }

    /// <summary>The text of <c>%message%</c>.</summary>
    public string? Message { get; set; }

    public int Progress => _step;

    public int? MaxSteps => _max;

    public void Start(int? max = null, int startAt = 0)
    {
        startAt = Math.Max(0, startAt);
        _startTime = _time.GetUtcNow();
        _step = startAt;
        if (max is not null)
            SetMaxSteps(max.Value);
        else if (_maxInferred)
            SetMaxSteps(0);
        if (_max is > 0 && startAt > _max)
            _max = startAt;
        _percent = startAt == 0 ? 0 : _max switch { null => 0, 0 => 1, var m => (double)startAt / m.Value };
        Display();
    }

    public void Advance(int step = 1) => SetProgress(_step + step);

    public void SetProgress(int step)
    {
        if (_max is > 0 && step > _max)
            _max = step;
        else if (step < 0)
            step = 0;
        var redrawFrequency = (_max ?? 10) / 10.0;
        var previousPeriod = redrawFrequency != 0 ? (int)(_step / redrawFrequency) : 0;
        var currentPeriod = redrawFrequency != 0 ? (int)(step / redrawFrequency) : 0;
        _step = step;
        _percent = _max switch { null => 0, 0 => 1, var m => (double)_step / m.Value };
        var interval = _hasWritten ? _time.GetElapsedTime(_lastWriteTimestamp).TotalSeconds : double.MaxValue;
        if (_max == step)
        {
            Display();
            return;
        }
        if (interval < MinSecondsBetweenRedraws)
            return;
        if (previousPeriod != currentPeriod || interval >= MaxSecondsBetweenRedraws)
            Display();
    }

    public void SetMaxSteps(int max)
    {
        _format = null;
        _maxInferred = false;
        if (max == 0)
        {
            _max = null;
            _stepWidth = 4;
        }
        else
        {
            _max = Math.Max(0, max);
            _stepWidth = _max.Value.ToString(CultureInfo.InvariantCulture).Length;
        }
        _percent = _max switch { null => 0, 0 => 1, var m => Math.Min(1, (double)_step / m.Value) };
    }

    public void Finish()
    {
        if (_max is > 0 && _step > _max)
            _max = _step;
        var max = _max;
        if (_max is null)
        {
            _max = _step;
            _percent = 1;
            _maxInferred = true;
        }
        if (_step == _max && !Overwrite && _lastDrawnStep == _step && (_lastDrawnMax == max || _lastDrawnMax == _max))
        {
            _lastDrawnMax = _max;
            return;
        }
        SetProgress(_max ?? _step);
    }

    /// <summary>Removes the bar (decorated output only).</summary>
    public void Clear()
    {
        if (!Overwrite)
            return;
        WriteOver("");
    }

    public void Display()
    {
        if (_output.Verbosity <= Verbosity.Quiet)
            return;
        _format ??= Format ?? (_max is > 0 ? " %current%/%max% [%bar%] %percent:3s%%" : " %current% [%bar%]");
        WriteOver(BuildLine());
        _lastDrawnStep = _step;
        _lastDrawnMax = _max;
    }

    private void WriteOver(string message)
    {
        if (_previousMessage == message)
            return;
        var original = message;
        if (Overwrite)
        {
            if (_previousMessage is not null)
            {
                var lineCount = _previousMessage.Count(static c => c == '\n');
                var erase = new StringBuilder();
                for (var i = 0; i < lineCount; i++)
                    erase.Append("\u001b[1G\u001b[2K\u001b[1A");
                erase.Append("\u001b[1G\u001b[2K");
                _output.WriteRaw(erase.ToString());
            }
        }
        else if (_previousMessage is not null)
        {
            message = "\n" + message;
        }
        _previousMessage = original;
        _lastWriteTimestamp = _time.GetTimestamp();
        _hasWritten = true;
        _output.Write(message);
        _writeCount++;
    }

    private string BuildLine()
    {
        var format = _format!;
        var line = new StringBuilder();
        var i = 0;
        while (i < format.Length)
        {
            if (format[i] != '%')
            {
                line.Append(format[i++]);
                continue;
            }
            var close = format.IndexOf('%', i + 1);
            if (close < 0)
            {
                line.Append(format, i, format.Length - i);
                break;
            }
            var placeholder = format[(i + 1)..close];
            if (placeholder.Length == 0)
            {
                line.Append('%');
                i = close;
                continue;
            }
            var colon = placeholder.IndexOf(':');
            var name = colon < 0 ? placeholder : placeholder[..colon];
            var spec = colon < 0 ? null : placeholder[(colon + 1)..];
            var text = Placeholder(name);
            if (text is null)
            {
                line.Append('%');
                i++;
                continue;
            }
            line.Append(spec is null ? text : Pad(text, spec));
            i = close + 1;
        }
        return line.ToString();
    }

    // sprintf('%3s') right-aligns; '%-6s' left-aligns.
    private static string Pad(string text, string spec)
    {
        var left = spec.StartsWith('-');
        var digits = spec.TrimStart('-').TrimEnd('s');
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var width))
            return text;
        return left ? text.PadRight(width) : text.PadLeft(width);
    }

    private string? Placeholder(string name) => name switch
    {
        "bar" => Bar(),
        "current" => _step.ToString(CultureInfo.InvariantCulture).PadLeft(_stepWidth),
        "max" => (_max ?? 0).ToString(CultureInfo.InvariantCulture),
        "percent" => Math.Floor(_percent * 100).ToString(CultureInfo.InvariantCulture),
        "elapsed" => FormatTime((_time.GetUtcNow() - _startTime).TotalSeconds),
        "message" => Message ?? "",
        _ => null,
    };

    private string Bar()
    {
        // Symfony's getBarOffset: with an unknown maximum the bar moves on with each redraw.
        var complete = _max is not null
            ? (int)Math.Floor(_percent * BarWidth)
            : (int)(Math.Min(5, BarWidth / 15.0) * _writeCount) % BarWidth;
        var display = Repeat(BarCharacter, complete);
        if (complete < BarWidth)
        {
            var empty = BarWidth - complete - TextWidth.Length(OutputFormatter.Strip(ProgressCharacter));
            display += ProgressCharacter + Repeat(EmptyBarCharacter, Math.Max(0, empty));
        }
        return display;
    }

    private static string Repeat(string text, int count) => count <= 0 ? "" : string.Concat(Enumerable.Repeat(text, count));

    private static string FormatTime(double seconds)
    {
        var s = (int)Math.Floor(seconds);
        return s < 60 ? s + " sec" + (s == 1 ? "" : "s") : s / 60 + " min" + (s / 60 == 1 ? "" : "s");
    }
}
