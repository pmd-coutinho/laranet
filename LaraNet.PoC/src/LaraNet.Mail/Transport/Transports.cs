using System.Collections.Concurrent;
using LaraNet.Mail.Mime;
using Microsoft.Extensions.Logging;

namespace LaraNet.Mail.Transport;

/// <summary>The SMTP envelope: who the server is told the message is from and to (Symfony's <c>Envelope</c>).</summary>
public sealed record SmtpEnvelope(Address Sender, IReadOnlyList<Address> Recipients)
{
    /// <summary>
    /// The envelope of a message as Symfony derives it: the Return-Path, else the Sender, else the first From;
    /// every To, Cc and Bcc address once.
    /// </summary>
    public static SmtpEnvelope Create(MimeMessage message)
    {
        var sender = message.ReturnPath ?? message.Sender ?? message.From.FirstOrDefault()
            ?? throw new InvalidOperationException("Unable to determine the sender of the message.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recipients = new List<Address>();
        foreach (var address in message.To.Concat(message.Cc).Concat(message.Bcc))
        {
            if (seen.Add(address.Email))
                recipients.Add(address);
        }
        if (recipients.Count == 0)
            throw new InvalidOperationException("An envelope must have at least one recipient.");
        return new SmtpEnvelope(new Address(sender.Email), recipients);
    }
}

/// <summary>A message a transport sent (Laravel's <c>SentMessage</c>, around Symfony's).</summary>
public sealed class SentMessage(MimeMessage original, SmtpEnvelope envelope, string raw, string debug)
{
    /// <summary>The message as built.</summary>
    public MimeMessage Original { get; } = original;

    public SmtpEnvelope Envelope { get; } = envelope;

    /// <summary>The <c>Message-ID</c>, without angle brackets.</summary>
    public string MessageId => Original.MessageId ?? string.Empty;

    /// <summary>The message as written (RFC 5322 text).</summary>
    public string Raw { get; } = raw;

    /// <summary>The SMTP conversation, for SMTP; empty for other transports.</summary>
    public string Debug { get; } = debug;

    public override string ToString() => Raw;
}

/// <summary>Sends messages: Symfony's <c>TransportInterface</c>.</summary>
public interface ITransport
{
    Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default);
}

/// <summary>Keeps every message in memory (the <c>array</c> mailer).</summary>
public sealed class ArrayTransport(TimeProvider? time = null) : ITransport
{
    private readonly ConcurrentQueue<SentMessage> _messages = new();

    /// <summary>The messages sent, oldest first.</summary>
    public IReadOnlyList<SentMessage> Messages => [.. _messages];

    /// <summary>Forgets every message.</summary>
    public void Flush() => _messages.Clear();

    public Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default)
    {
        var sent = new SentMessage(message, envelope ?? SmtpEnvelope.Create(message), MimeWriter.ToString(message, time), string.Empty);
        _messages.Enqueue(sent);
        return Task.FromResult(sent);
    }

    public override string ToString() => "array";
}

/// <summary>Writes every message to a logger at debug level (the <c>log</c> mailer).</summary>
public sealed class LogTransport(ILogger logger, TimeProvider? time = null) : ITransport
{
    public Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default)
    {
        var raw = MimeWriter.ToString(message, time);
        // As sent. Laravel's LogTransport also decodes quoted-printable parts for reading (a recorded difference).
        logger.LogDebug("{Message}", raw);
        return Task.FromResult(new SentMessage(message, envelope ?? SmtpEnvelope.Create(message), raw, string.Empty));
    }

    public override string ToString() => "log";
}

/// <summary>
/// Symfony's <c>RoundRobinTransport</c>: starts at a random transport and moves to the next for each message; a
/// transport that fails is left out for <c>retryAfter</c> seconds, and the message goes to the next one.
/// </summary>
public class RoundRobinTransport : ITransport
{
    private readonly IReadOnlyList<ITransport> _transports;
    private readonly TimeSpan _retryAfter;
    private readonly TimeProvider _time;
    private readonly Dictionary<ITransport, DateTimeOffset> _dead = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _lock = new();
    private int _cursor = -1;

    public RoundRobinTransport(IReadOnlyList<ITransport> transports, int retryAfterSeconds = 60, TimeProvider? time = null)
    {
        if (transports.Count == 0)
            throw new ArgumentException($"\"{GetType().Name}\" must have at least one transport configured.", nameof(transports));
        _transports = transports;
        _retryAfter = TimeSpan.FromSeconds(retryAfterSeconds);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The transports, in order.</summary>
    public IReadOnlyList<ITransport> Transports => _transports;

    public async Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default)
    {
        var errors = new List<Exception>();
        while (NextTransport() is { } transport)
        {
            try
            {
                return await transport.SendAsync(message, envelope, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors.Add(e);
                lock (_lock)
                    _dead[transport] = _time.GetUtcNow();
            }
        }
        throw new TransportException("All transports failed: " + string.Join(" ", errors.Select(static e => e.Message)), errors);
    }

    /// <summary>The transport for the next message, or null when all are failing.</summary>
    private ITransport? NextTransport()
    {
        lock (_lock)
        {
            if (_cursor < 0)
                _cursor = InitialCursor(_transports.Count);
            var start = _cursor;
            do
            {
                var transport = _transports[_cursor];
                if (!_dead.TryGetValue(transport, out var since) || _time.GetUtcNow() - since > _retryAfter)
                {
                    _dead.Remove(transport);
                    _cursor = MoveCursor(_cursor, _transports.Count);
                    return transport;
                }
                _cursor = (_cursor + 1) % _transports.Count;
            }
            while (_cursor != start);
            return null;
        }
    }

    /// <summary>Round robin starts at a random transport; failover always at the first.</summary>
    protected virtual int InitialCursor(int count) => Random.Shared.Next(count);

    /// <summary>Round robin moves on after each message; failover stays on the transport that works.</summary>
    protected virtual int MoveCursor(int cursor, int count) => (cursor + 1) % count;

    public override string ToString() => "roundrobin(" + string.Join(" ", _transports) + ")";
}

/// <summary>
/// Symfony's <c>FailoverTransport</c>: always the first transport that works; one that fails is left out for
/// <c>retryAfter</c> seconds and the next one takes the message.
/// </summary>
public sealed class FailoverTransport(IReadOnlyList<ITransport> transports, int retryAfterSeconds = 60, TimeProvider? time = null)
    : RoundRobinTransport(transports, retryAfterSeconds, time)
{
    protected override int InitialCursor(int count) => 0;

    protected override int MoveCursor(int cursor, int count) => cursor;

    public override string ToString() => "failover(" + string.Join(" ", Transports) + ")";
}

/// <summary>A transport could not send a message.</summary>
public sealed class TransportException : Exception
{
    public TransportException(string message, Exception? inner = null) : base(message, inner) { }

    public TransportException(string message, IReadOnlyList<Exception> errors) : base(message, errors.Count > 0 ? errors[^1] : null)
        => Errors = errors;

    public TransportException() { }

    public TransportException(string message) : base(message) { }

    /// <summary>The SMTP reply code when the server answered with an unexpected one (Symfony's <c>UnexpectedResponseException</c> code).</summary>
    public int? Code { get; init; }

    /// <summary>For a failover or round robin, the failure of each transport tried.</summary>
    public IReadOnlyList<Exception> Errors { get; } = [];

    /// <summary>The SMTP conversation up to the failure, when there was one.</summary>
    public string Debug { get; init; } = string.Empty;
}
