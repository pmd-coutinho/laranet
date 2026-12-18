using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Logging;

/// <summary>Monolog's (RFC 5424) levels, with Monolog's numbers.</summary>
public enum LogSeverity
{
    Debug = 100,
    Info = 200,
    Notice = 250,
    Warning = 300,
    Error = 400,
    Critical = 500,
    Alert = 550,
    Emergency = 600,
}

/// <summary>One log entry as a channel writes it: Monolog's <c>LogRecord</c>.</summary>
/// <param name="Time">When it was logged.</param>
/// <param name="Channel">The channel's name (Laravel: the environment, <c>local</c> or <c>production</c>, unless the channel sets <c>name</c>).</param>
/// <param name="Level">The level.</param>
/// <param name="Message">The message, placeholders replaced.</param>
/// <param name="Context">The record's context: shared context, the channel's <c>withContext</c>, then the call's.</param>
/// <param name="Extra">Laravel's <c>Context</c> values (never the hidden ones).</param>
public sealed record LogRecord(
    DateTimeOffset Time,
    string Channel,
    LogSeverity Level,
    string Message,
    IReadOnlyDictionary<string, object?> Context,
    IReadOnlyDictionary<string, object?> Extra);

/// <summary>Level names and conversions.</summary>
public static class LogSeverities
{
    /// <summary>Monolog's level name: <c>DEBUG</c>, <c>INFO</c>, <c>NOTICE</c> ...</summary>
    public static string Name(LogSeverity level) => level switch
    {
        LogSeverity.Debug => "DEBUG",
        LogSeverity.Info => "INFO",
        LogSeverity.Notice => "NOTICE",
        LogSeverity.Warning => "WARNING",
        LogSeverity.Error => "ERROR",
        LogSeverity.Critical => "CRITICAL",
        LogSeverity.Alert => "ALERT",
        LogSeverity.Emergency => "EMERGENCY",
        _ => level.ToString().ToUpperInvariant(),
    };

    /// <summary>Laravel's <c>level</c> option (<c>debug</c>, <c>info</c> ...); throws on an unknown one, as Laravel does.</summary>
    public static LogSeverity Parse(string? level) => (level ?? "debug").ToLowerInvariant() switch
    {
        "debug" => LogSeverity.Debug,
        "info" => LogSeverity.Info,
        "notice" => LogSeverity.Notice,
        "warning" => LogSeverity.Warning,
        "error" => LogSeverity.Error,
        "critical" => LogSeverity.Critical,
        "alert" => LogSeverity.Alert,
        "emergency" => LogSeverity.Emergency,
        _ => throw new InvalidOperationException("Invalid log level."),
    };

    /// <summary>A Microsoft.Extensions.Logging level as Monolog's (trace counts as debug).</summary>
    public static LogSeverity FromLogLevel(LogLevel level) => level switch
    {
        LogLevel.Trace or LogLevel.Debug => LogSeverity.Debug,
        LogLevel.Information => LogSeverity.Info,
        LogLevel.Warning => LogSeverity.Warning,
        LogLevel.Error => LogSeverity.Error,
        _ => LogSeverity.Critical,
    };

    /// <summary>The nearest Microsoft.Extensions.Logging level (notice is information; alert and emergency are critical).</summary>
    public static LogLevel ToLogLevel(LogSeverity level) => level switch
    {
        LogSeverity.Debug => LogLevel.Debug,
        LogSeverity.Info or LogSeverity.Notice => LogLevel.Information,
        LogSeverity.Warning => LogLevel.Warning,
        LogSeverity.Error => LogLevel.Error,
        _ => LogLevel.Critical,
    };
}

/// <summary>
/// Monolog's <c>LineFormatter</c> as Laravel configures it (<c>new LineFormatter(null, 'Y-m-d H:i:s', true, true, true)</c>
/// with stack traces): <c>[2026-12-18 10:00:00] production.ERROR: message {"context":1} {"extra":2}</c>. Empty
/// context or extra print nothing (the spaces around them stay, as in Monolog). Line breaks in messages are kept.
/// </summary>
public static class LineFormatter
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = true,
    };

    /// <summary>The record as one line (ending in <c>\n</c>).</summary>
    public static string Format(LogRecord record, string dateFormat = "yyyy-MM-dd HH:mm:ss")
    {
        var builder = new StringBuilder(128);
        builder.Append('[').Append(record.Time.ToString(dateFormat, CultureInfo.InvariantCulture)).Append("] ");
        builder.Append(record.Channel).Append('.').Append(LogSeverities.Name(record.Level)).Append(": ");
        builder.Append(record.Message).Append(' ');
        if (record.Context.Count > 0)
            builder.Append(Json(record.Context));
        builder.Append(' ');
        if (record.Extra.Count > 0)
            builder.Append(Json(record.Extra));
        builder.Append('\n');
        return builder.ToString();
    }

    /// <summary>The line without the date or the line break: Monolog's syslog format.</summary>
    public static string FormatBody(LogRecord record)
    {
        var builder = new StringBuilder(96);
        builder.Append(record.Channel).Append('.').Append(LogSeverities.Name(record.Level)).Append(": ").Append(record.Message).Append(' ');
        if (record.Context.Count > 0)
            builder.Append(Json(record.Context));
        builder.Append(' ');
        if (record.Extra.Count > 0)
            builder.Append(Json(record.Extra));
        return builder.ToString();
    }

    /// <summary>Monolog's JSON for a context map: slashes and Unicode unescaped, floats keep a zero fraction.</summary>
    public static string Json(IReadOnlyDictionary<string, object?> values)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            WriteValue(writer, values, 0);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static void WriteValue(Utf8JsonWriter writer, object? value, int depth)
    {
        if (depth > 9)
        {
            // Monolog's NormalizerFormatter stops at depth 9.
            writer.WriteStringValue("Over 9 levels deep, aborting normalization");
            return;
        }
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string s: writer.WriteStringValue(s); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case int or long or short or byte or sbyte or ushort or uint:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case ulong ul: writer.WriteNumberValue(ul); break;
            case double or float or decimal:
                var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (!double.IsFinite(d))
                    writer.WriteStringValue(double.IsNaN(d) ? "NaN" : d > 0 ? "INF" : "-INF");
                else if (d == Math.Floor(d) && Math.Abs(d) < 1e15)
                    writer.WriteRawValue(d.ToString("0.0", CultureInfo.InvariantCulture), skipInputValidation: true);
                else
                    writer.WriteNumberValue(d);
                break;
            case DateTimeOffset dto: writer.WriteStringValue(dto.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)); break;
            case DateTime dt: writer.WriteStringValue(dt.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture)); break;
            case Exception exception: writer.WriteStringValue(FormatException(exception)); break;
            case IEnumerable<KeyValuePair<string, object?>> map:
                writer.WriteStartObject();
                foreach (var (k, v) in map)
                {
                    writer.WritePropertyName(k);
                    WriteValue(writer, v, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case IDictionary dictionary:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                    WriteValue(writer, entry.Value, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable sequence:
                writer.WriteStartArray();
                foreach (var item in sequence)
                    WriteValue(writer, item, depth + 1);
                writer.WriteEndArray();
                break;
            case IFormattable formattable: writer.WriteStringValue(formattable.ToString(null, CultureInfo.InvariantCulture)); break;
            default:
                // Monolog prints an object without __toString as [object] (Class); .NET objects print by type.
                var text = value.ToString();
                writer.WriteStringValue(text is null || text == value.GetType().ToString() ? $"[object] ({value.GetType().FullName})" : text);
                break;
        }
    }

    /// <summary>
    /// Monolog's exception string with stack traces: <c>[object] (Type(code: 0): message at file:line)</c>, then
    /// <c>[stacktrace]</c> and the trace, and <c>[previous exception]</c> for inner exceptions.
    /// </summary>
    public static string FormatException(Exception exception)
    {
        var builder = new StringBuilder();
        Append(builder, exception, previous: false);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, Exception exception, bool previous)
    {
        if (previous)
            builder.Append("\n[previous exception] ");
        var frame = new System.Diagnostics.StackTrace(exception, fNeedFileInfo: true).GetFrames().FirstOrDefault(static f => f.GetFileName() is not null);
        builder.Append("[object] (").Append(exception.GetType().FullName).Append("(code: ").Append(exception.HResult.ToString(CultureInfo.InvariantCulture))
            .Append("): ").Append(exception.Message);
        if (frame is not null)
            builder.Append(" at ").Append(frame.GetFileName()).Append(':').Append(frame.GetFileLineNumber().ToString(CultureInfo.InvariantCulture));
        builder.Append(')');
        if (exception.StackTrace is { Length: > 0 } trace)
            builder.Append("\n[stacktrace]\n").Append(trace);
        if (exception.InnerException is { } inner)
            Append(builder, inner, previous: true);
    }

    /// <summary>
    /// Monolog's <c>PsrLogMessageProcessor</c> (Laravel's <c>replace_placeholders</c>): <c>{key}</c> in the message becomes
    /// the context value: scalars as PHP prints them, null as nothing, arrays as <c>array</c> and their JSON.
    /// </summary>
    public static string ReplacePlaceholders(string message, IReadOnlyDictionary<string, object?> context)
    {
        if (context.Count == 0 || !message.Contains('{'))
            return message;
        var builder = new StringBuilder(message.Length);
        var i = 0;
        while (i < message.Length)
        {
            var open = message.IndexOf('{', i);
            if (open < 0)
                break;
            var close = message.IndexOf('}', open + 1);
            if (close < 0)
                break;
            var key = message.Substring(open + 1, close - open - 1);
            if (context.TryGetValue(key, out var value))
            {
                builder.Append(message, i, open - i).Append(Placeholder(value));
                i = close + 1;
            }
            else
            {
                builder.Append(message, i, open + 1 - i);
                i = open + 1;
            }
        }
        builder.Append(message, i, message.Length - i);
        return builder.ToString();
    }

    private static string Placeholder(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "1" : string.Empty,
        double or float or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
        Exception e => $"[object {e.GetType().FullName}]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable<KeyValuePair<string, object?>> or IDictionary or IEnumerable => "array" + JsonOf(value),
        _ => $"[object {value.GetType().FullName}]",
    };

    private static string JsonOf(object value)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            WriteValue(writer, value, 0);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
