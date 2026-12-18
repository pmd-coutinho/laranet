using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace LaraNet.Core.Logging;

/// <summary>Where a channel writes: Monolog's handler. A handler skips records below its <see cref="Level"/>.</summary>
public interface ILogHandler
{
    /// <summary>The lowest level written.</summary>
    LogSeverity Level { get; }

    /// <summary>Writes the record.</summary>
    void Write(LogRecord record);
}

/// <summary>Monolog's <c>NullHandler</c> (the <c>null</c> channel).</summary>
public sealed class NullLogHandler : ILogHandler
{
    public static readonly NullLogHandler Instance = new();

    public LogSeverity Level => LogSeverity.Emergency + 1;

    public void Write(LogRecord record)
    {
    }
}

/// <summary>A handler that formats records as lines (Monolog's <c>LineFormatter</c>, or the given function).</summary>
public abstract class LineLogHandler(LogSeverity level, Func<LogRecord, string>? formatter = null) : ILogHandler
{
    public LogSeverity Level { get; } = level;

    protected string Format(LogRecord record) => formatter is null ? LineFormatter.Format(record) : formatter(record);

    public abstract void Write(LogRecord record);
}

/// <summary>
/// Monolog's <c>StreamHandler</c> on a file (the <c>single</c> channel): appends lines, creating the file and its
/// directory. Writers in one process share a lock per file.
/// </summary>
public sealed class FileLogHandler(string path, LogSeverity level, Func<LogRecord, string>? formatter = null, UnixFileMode? permission = null)
    : LineLogHandler(level, formatter)
{
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.Ordinal);

    /// <summary>The file, as a full path.</summary>
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public override void Write(LogRecord record) => Append(Path, Format(record), permission);

    internal static void Append(string path, string line, UnixFileMode? permission)
    {
        var gate = Locks.GetOrAdd(path, static _ => new object());
        lock (gate)
        {
            if (System.IO.Path.GetDirectoryName(path) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
            if (permission is { } mode && !OperatingSystem.IsWindows())
                options.UnixCreateMode = mode;
            using var stream = new FileStream(path, options);
            stream.Write(Encoding.UTF8.GetBytes(line));
        }
    }
}

/// <summary>
/// Monolog's <c>RotatingFileHandler</c> (the <c>daily</c> channel): <c>laravel.log</c> becomes <c>laravel-2026-12-18.log</c>,
/// one file a day, keeping the newest <see cref="Days"/> files (0 keeps all).
/// </summary>
public sealed class DailyFileLogHandler(string path, int days, LogSeverity level, TimeProvider? time = null, Func<LogRecord, string>? formatter = null, UnixFileMode? permission = null)
    : LineLogHandler(level, formatter)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private string? _lastFile;

    public string BasePath { get; } = System.IO.Path.GetFullPath(path);

    public int Days { get; } = days;

    /// <summary>The file for <paramref name="date"/>: the base name, a dash and the date, then the extension.</summary>
    public string FileFor(DateTimeOffset date)
    {
        var directory = System.IO.Path.GetDirectoryName(BasePath) ?? string.Empty;
        var name = System.IO.Path.GetFileNameWithoutExtension(BasePath);
        var extension = System.IO.Path.GetExtension(BasePath);
        return System.IO.Path.Combine(directory, name + "-" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + extension);
    }

    public override void Write(LogRecord record)
    {
        var file = FileFor(_time.GetUtcNow());
        FileLogHandler.Append(file, Format(record), permission);
        if (!string.Equals(Interlocked.Exchange(ref _lastFile, file), file, StringComparison.Ordinal))
            Rotate();
    }

    /// <summary>Deletes the oldest dated files beyond <see cref="Days"/>, as Monolog does when a new file starts.</summary>
    internal void Rotate()
    {
        if (Days <= 0)
            return;
        var directory = System.IO.Path.GetDirectoryName(BasePath);
        if (directory is null || !Directory.Exists(directory))
            return;
        var name = System.IO.Path.GetFileNameWithoutExtension(BasePath);
        var extension = System.IO.Path.GetExtension(BasePath);
        var files = Directory.EnumerateFiles(directory, name + "-*" + extension)
            .Where(f => IsDated(System.IO.Path.GetFileName(f), name, extension))
            .OrderByDescending(static f => f, StringComparer.Ordinal)
            .Skip(Days);
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsDated(string file, string name, string extension)
    {
        var date = file.AsSpan(name.Length + 1, file.Length - name.Length - 1 - extension.Length);
        return date.Length == 10 && DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }
}

/// <summary>Monolog's <c>StreamHandler</c> on a stream: <c>php://stderr</c> (the <c>stderr</c> channel) or <c>php://stdout</c>.</summary>
public sealed class StreamLogHandler(TextWriter writer, LogSeverity level, Func<LogRecord, string>? formatter = null) : LineLogHandler(level, formatter)
{
    private readonly object _gate = new();

    public override void Write(LogRecord record)
    {
        var line = Format(record);
        lock (_gate)
        {
            writer.Write(line);
            writer.Flush();
        }
    }
}

/// <summary>
/// Monolog's <c>SyslogHandler</c> (the <c>syslog</c> channel): RFC 3164 datagrams to the local syslog socket
/// (<c>/dev/log</c>), with the facility (<c>LOG_USER</c> by default) and the application's name as the ident. Where
/// there is no such socket (Windows, containers without syslog) records are dropped, and the connection is tried again
/// with the next record, as <c>syslog(3)</c> does.
/// </summary>
public sealed class SyslogLogHandler : LineLogHandler, IDisposable
{
    private readonly string _ident;
    private readonly int _facility;
    private readonly string _socketPath;
    private Socket? _socket;
    private readonly object _gate = new();

    /// <param name="ident">The program name in each line (Laravel's <c>Str::snake(app.name, '-')</c>).</param>
    /// <param name="facility">The facility code (<see cref="Facility"/>).</param>
    /// <param name="level">The lowest level written.</param>
    /// <param name="socketPath">The local syslog socket.</param>
    /// <param name="formatter">The record's text; Monolog's syslog format (no date) when null. The <c>syslog</c>
    /// driver passes Laravel's default line format, as Laravel's <c>prepareHandler</c> sets it.</param>
    public SyslogLogHandler(string ident, int facility, LogSeverity level, string socketPath = "/dev/log", Func<LogRecord, string>? formatter = null)
        : base(level, formatter ?? (static r => LineFormatter.FormatBody(r)))
    {
        _ident = ident;
        _facility = facility;
        _socketPath = socketPath;
    }

    /// <summary>A facility name (<c>LOG_USER</c>, <c>LOG_LOCAL0</c> ... <c>LOG_LOCAL7</c>, <c>LOG_DAEMON</c>) as its code.</summary>
    public static int Facility(string? name) => (name ?? "LOG_USER").ToUpperInvariant() switch
    {
        "LOG_KERN" => 0,
        "LOG_USER" => 8,
        "LOG_MAIL" => 16,
        "LOG_DAEMON" => 24,
        "LOG_AUTH" => 32,
        "LOG_SYSLOG" => 40,
        "LOG_LPR" => 48,
        "LOG_NEWS" => 56,
        "LOG_UUCP" => 64,
        "LOG_CRON" => 72,
        "LOG_AUTHPRIV" => 80,
        "LOG_LOCAL0" => 128,
        "LOG_LOCAL1" => 136,
        "LOG_LOCAL2" => 144,
        "LOG_LOCAL3" => 152,
        "LOG_LOCAL4" => 160,
        "LOG_LOCAL5" => 168,
        "LOG_LOCAL6" => 176,
        "LOG_LOCAL7" => 184,
        _ => throw new InvalidOperationException($"Unknown syslog facility [{name}]."),
    };

    private static int Severity(LogSeverity level) => level switch
    {
        LogSeverity.Debug => 7,
        LogSeverity.Info => 6,
        LogSeverity.Notice => 5,
        LogSeverity.Warning => 4,
        LogSeverity.Error => 3,
        LogSeverity.Critical => 2,
        LogSeverity.Alert => 1,
        _ => 0,
    };

    public override void Write(LogRecord record)
    {
        // syslog(3) frames the formatted record; a trailing newline is not part of the message.
        var message = $"<{_facility + Severity(record.Level)}>{_ident}[{Environment.ProcessId}]: {Format(record).TrimEnd('\n')}";
        var bytes = Encoding.UTF8.GetBytes(message);
        lock (_gate)
        {
            try
            {
                if (_socket is null)
                {
                    _socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
                    _socket.Connect(new UnixDomainSocketEndPoint(_socketPath));
                    // A stalled daemon must not block the application for good: a record that waits longer is dropped.
                    _socket.SendTimeout = 2_000;
                }
                try
                {
                    // The whole record, as syslog(3) sends it, whenever the socket takes it.
                    _socket.Send(bytes);
                }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.MessageSize && bytes.Length > MaxDatagramBytes)
                {
                    // Only now, when the transport refuses the size: cut to a quarter of the socket's send buffer (a datagram
                    // that fills the daemon's queue would block every later record), and failing that to the size every local daemon takes.
                    var limit = Math.Max(MaxDatagramBytes, _socket.SendBufferSize / 4);
                    try
                    {
                        _socket.Send(Truncate(bytes, limit));
                    }
                    catch (SocketException retry) when (retry.SocketErrorCode == SocketError.MessageSize && limit > MaxDatagramBytes)
                    {
                        _socket.Send(Truncate(bytes, MaxDatagramBytes));
                    }
                }
            }
            catch (Exception error) when (error is SocketException or PlatformNotSupportedException or IOException)
            {
                // As syslog(3) does: drop this record, close the socket and connect again on the next one, so a
                // restarted daemon (ECONNREFUSED, ENOENT) or a full queue never turns the channel off for good.
                _socket?.Dispose();
                _socket = null;
            }
        }
    }

    /// <summary>
    /// The size a record is cut to when even the socket's own limit fails: 8 KiB, rsyslog's default
    /// <c>maxMessageSize</c>. A record is cut only when the socket refuses it (EMSGSIZE, above <c>net.core.wmem_default</c>,
    /// about 208 KiB on Linux), first to a quarter of the send buffer, on a character boundary, so a very long record is
    /// shortened instead of lost. A record the socket takes is always sent whole.
    /// </summary>
    public const int MaxDatagramBytes = 8192;

    private static byte[] Truncate(byte[] bytes, int limit)
    {
        var length = Math.Min(limit, bytes.Length - 1);
        while (length > 0 && (bytes[length] & 0xC0) == 0x80)
            length--;
        return bytes.AsSpan(0, length).ToArray();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _socket?.Dispose();
            _socket = null;
        }
    }
}
