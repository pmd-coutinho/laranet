using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using LaraNet.Mail.Mime;

namespace LaraNet.Mail.Transport;

/// <summary>The <c>smtp</c> mailer's settings (<c>config/mail.php</c> <c>mailers.smtp</c>).</summary>
public sealed class SmtpOptions
{
    /// <summary><c>smtp</c> (STARTTLS when the server offers it) or <c>smtps</c> (TLS from the start).</summary>
    public string? Scheme { get; set; }

    /// <summary>A DSN, <c>smtp://user:pass@host:port?local_domain=...</c>; its parts override the other settings.</summary>
    public string? Url { get; set; }

    public string Host { get; set; } = "127.0.0.1";

    /// <summary>Default 2525 as in Laravel's config; 465 means implicit TLS, as in Symfony.</summary>
    public int Port { get; set; } = 2525;

    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>
    /// Seconds each read from or write to the server may take (Symfony's stream timeout, <c>stream_set_timeout</c>);
    /// null is PHP's <c>default_socket_timeout</c>, 60. It is not a deadline for the whole message.
    /// </summary>
    public int? Timeout { get; set; }

    /// <summary>Messages sent on one connection before it is closed and opened again (Symfony's <c>restart_threshold</c>, 100); 0 never restarts.</summary>
    public int RestartThreshold { get; set; } = 100;

    /// <summary>The name sent with <c>EHLO</c>; default the machine's name, as Symfony's is.</summary>
    public string? LocalDomain { get; set; }

    /// <summary>Use <c>STARTTLS</c> when offered (Symfony's <c>auto_tls</c>, default on).</summary>
    public bool AutoTls { get; set; } = true;

    /// <summary>Require TLS: fail when the server does not offer <c>STARTTLS</c> (Symfony's <c>require_tls</c>).</summary>
    public bool RequireTls { get; set; }

    /// <summary>Checks the server's certificate; set to accept a self-signed certificate in development.</summary>
    public RemoteCertificateValidationCallback? CertificateValidation { get; set; }

    /// <summary>
    /// PHP's <c>FILTER_VALIDATE_BOOL</c>, which Symfony applies to <c>auto_tls</c> and <c>require_tls</c>:
    /// <c>1</c>, <c>true</c>, <c>on</c> and <c>yes</c>, in any case, are true; anything else is false.
    /// </summary>
    public static bool IsTrue(string? value)
        => value?.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";

    internal SmtpOptions Resolve()
    {
        if (Url is not { Length: > 0 } url)
            return this;
        var uri = new Uri(url);
        var resolved = (SmtpOptions)MemberwiseClone();
        resolved.Url = null;
        resolved.Scheme = uri.Scheme;
        resolved.Host = uri.Host;
        if (uri.Port > 0)
            resolved.Port = uri.Port;
        if (uri.UserInfo.Length > 0)
        {
            var parts = uri.UserInfo.Split(':', 2);
            resolved.Username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1)
                resolved.Password = Uri.UnescapeDataString(parts[1]);
        }
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            var value = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty;
            switch (kv[0])
            {
                case "local_domain":
                    resolved.LocalDomain = value;
                    break;
                case "auto_tls":
                    resolved.AutoTls = IsTrue(value);
                    break;
                case "require_tls":
                    resolved.RequireTls = IsTrue(value);
                    break;
                case "restart_threshold" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var threshold):
                    resolved.RestartThreshold = threshold;
                    break;
            }
        }
        return resolved;
    }
}

/// <summary>
/// The <c>smtp</c> mailer: a minimal ESMTP client (RFC 5321) in the manner of Symfony's <c>EsmtpTransport</c>. The
/// connection stays open between messages (<c>RSET</c> before each one after the first, a <c>NOOP</c> after 100
/// seconds idle, a new connection after <see cref="SmtpOptions.RestartThreshold"/> messages) and is dropped after any
/// failure, cancellation or timeout, so a half-finished transaction is never reused. One message at a time per
/// transport.
/// </summary>
public sealed class SmtpTransport : ITransport, IAsyncDisposable
{
    private readonly SmtpOptions _options;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _client;
    private Stream? _stream;
    private StreamReader? _reader;
    private HashSet<string> _capabilities = new(StringComparer.OrdinalIgnoreCase);
    private string[] _authMechanisms = [];
    private DateTimeOffset _lastUse;
    private bool _used;
    private int _sentOnConnection;
    private StringBuilder _debug = new();

    public SmtpTransport(SmtpOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Resolve();
        // EHLO carries it as given: a CR or LF would add an SMTP command.
        if (_options.LocalDomain is { } localDomain && !Mime.MimeRules.IsDomain(localDomain))
            throw new ArgumentException($"The local domain \"{localDomain.ReplaceLineEndings("\\n")}\" is not a host name or an address literal.", nameof(options));
        _time = time ?? TimeProvider.System;
    }

    private TimeSpan Timeout => TimeSpan.FromSeconds(_options.Timeout ?? 60);

    private bool ImplicitTls => string.Equals(_options.Scheme, "smtps", StringComparison.OrdinalIgnoreCase) || (_options.Scheme is null && _options.Port == 465);

    public async Task<SentMessage> SendAsync(MimeMessage message, SmtpEnvelope? envelope = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        envelope ??= SmtpEnvelope.Create(message);
        return await SendRawAsync(message, envelope, MimeWriter.ToString(message, _time), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends text already written as MIME. The writer never leaves a bare CR or LF, so this is also where tests hand
    /// the transport text that has them, to check that <see cref="DataBody"/> still guards the data phase.
    /// </summary>
    internal async Task<SentMessage> SendRawAsync(MimeMessage message, SmtpEnvelope envelope, string raw, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SentMessage sent;
            try
            {
                await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
                var start = _debug.Length;
                await DeliverAsync(envelope, raw, cancellationToken).ConfigureAwait(false);
                _lastUse = _time.GetUtcNow();
                _used = true;
                sent = new SentMessage(message, envelope, raw, _debug.ToString(start, _debug.Length - start));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The transaction stopped part way: the server may still send replies for it, or be reading DATA.
                // The connection is dropped so the next message starts on a clean one (Symfony's stream->terminate()).
                Close();
                throw;
            }
            catch (Exception e)
            {
                var debug = _debug.ToString();
                Close();
                if (e is TransportException transport)
                    throw new TransportException(transport.Message, transport.InnerException) { Debug = debug, Code = transport.Code };
                throw new TransportException($"Connection could not be established with host \"{_options.Host}:{_options.Port}\": {e.Message}", e) { Debug = debug };
            }
            // Symfony's restart_threshold: after so many messages the connection is closed and the next send opens a new one.
            if (_options.RestartThreshold > 0 && ++_sentOnConnection >= _options.RestartThreshold)
                await QuitAsync().ConfigureAwait(false);
            return sent;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DeliverAsync(SmtpEnvelope envelope, string raw, CancellationToken ct)
    {
        if (_used)
            await CommandAsync("RSET", [250], ct).ConfigureAwait(false);
        var utf8 = !IsAscii(envelope.Sender.EncodedEmail) || envelope.Recipients.Any(static r => !IsAscii(r.EncodedEmail));
        if (utf8 && !_capabilities.Contains("SMTPUTF8"))
            throw new TransportException("Invalid addresses: non-ASCII characters not supported in local-part of email.");
        await CommandAsync($"MAIL FROM:<{envelope.Sender.EncodedEmail}>" + (utf8 ? " SMTPUTF8" : string.Empty), [250], ct).ConfigureAwait(false);
        foreach (var recipient in envelope.Recipients)
            await CommandAsync($"RCPT TO:<{recipient.EncodedEmail}>", [250, 251, 252], ct).ConfigureAwait(false);
        await CommandAsync("DATA", [354], ct).ConfigureAwait(false);
        await WriteDataAsync(DataBody(raw), ct).ConfigureAwait(false);
        await ExpectAsync([250], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The DATA payload: every bare CR and bare LF made CRLF (RFC 5321 2.3.8; Symfony's <c>AbstractStream::replace</c>),
    /// so no <c>&lt;LF&gt;.&lt;CR&gt;&lt;LF&gt;</c> can end the data early on a lenient server (SMTP smuggling); then
    /// dot-stuffing (RFC 5321 4.5.2) and the terminating line.
    /// </summary>
    internal static string DataBody(string raw)
    {
        var builder = new StringBuilder(raw.Length + 64);
        var lineStart = true;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n')
                    i++;
                builder.Append("\r\n");
                lineStart = true;
                continue;
            }
            if (lineStart && c == '.')
                builder.Append('.');
            builder.Append(c);
            lineStart = false;
        }
        if (!lineStart)
            builder.Append("\r\n");
        return builder.Append(".\r\n").ToString();
    }

    private static bool IsAscii(string value) => value.All(static c => c < 128);

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_stream is not null)
        {
            if (_time.GetUtcNow() - _lastUse < TimeSpan.FromSeconds(100))
                return;
            try
            {
                await CommandAsync("NOOP", [250], ct).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is TransportException or IOException or SocketException)
            {
                Close();
            }
        }
        _debug = new StringBuilder();
        _used = false;
        _sentOnConnection = 0;
        _client = new TcpClient { NoDelay = true };
        await TimedAsync(t => _client.ConnectAsync(_options.Host, _options.Port, t), ct).ConfigureAwait(false);
        _stream = _client.GetStream();
        if (ImplicitTls)
            await StartTlsAsync(ct).ConfigureAwait(false);
        _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        await ExpectAsync([220], ct).ConfigureAwait(false);
        await HelloAsync(ct).ConfigureAwait(false);
        if (!ImplicitTls && _options.AutoTls && _capabilities.Contains("STARTTLS"))
        {
            await CommandAsync("STARTTLS", [220], ct).ConfigureAwait(false);
            await StartTlsAsync(ct).ConfigureAwait(false);
            _reader = new StreamReader(_stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            await HelloAsync(ct).ConfigureAwait(false);
        }
        else if (_options.RequireTls && !ImplicitTls)
        {
            throw new TransportException("TLS required but neither TLS or STARTTLS are in use.");
        }
        if (_options.Username is { Length: > 0 } username)
            await AuthenticateAsync(username, _options.Password ?? string.Empty, ct).ConfigureAwait(false);
    }

    private async Task StartTlsAsync(CancellationToken ct)
    {
        var ssl = new SslStream(_stream!, leaveInnerStreamOpen: false, _options.CertificateValidation);
        _stream = ssl;
        await TimedAsync(t => new ValueTask(ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = _options.Host,
            EnabledSslProtocols = SslProtocols.None,
        }, t)), ct).ConfigureAwait(false);
    }

    private async Task HelloAsync(CancellationToken ct)
    {
        var domain = _options.LocalDomain ?? LocalDomain();
        string[] lines;
        try
        {
            lines = await CommandAsync("EHLO " + domain, [250], ct).ConfigureAwait(false);
        }
        catch (TransportException)
        {
            await CommandAsync("HELO " + domain, [250], ct).ConfigureAwait(false);
            _capabilities = new(StringComparer.OrdinalIgnoreCase);
            _authMechanisms = [];
            return;
        }
        _capabilities = new(StringComparer.OrdinalIgnoreCase);
        _authMechanisms = [];
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            _capabilities.Add(parts[0]);
            if (string.Equals(parts[0], "AUTH", StringComparison.OrdinalIgnoreCase))
                _authMechanisms = parts[1..];
        }
    }

    private static string LocalDomain()
    {
        var name = System.Net.Dns.GetHostName();
        return string.IsNullOrEmpty(name) || name.Contains(' ') ? "[127.0.0.1]" : name;
    }

    /// <summary>
    /// Symfony's <c>EsmtpTransport::handleAuth</c>: the authenticators CRAM-MD5, LOGIN, PLAIN and XOAUTH2 in that order,
    /// each only when the server offers it; after a refusal, <c>RSET</c> and the next one.
    /// </summary>
    private async Task AuthenticateAsync(string username, string password, CancellationToken ct)
    {
        var modes = _authMechanisms.Select(static m => m.ToLowerInvariant()).ToArray();
        var tried = new List<string>();
        var errors = new List<string>();
        foreach (var keyword in (string[])["CRAM-MD5", "LOGIN", "PLAIN", "XOAUTH2"])
        {
            if (!modes.Contains(keyword.ToLowerInvariant()))
                continue;
            tried.Add(keyword);
            try
            {
                await AuthenticateWithAsync(keyword, username, password, ct).ConfigureAwait(false);
                return;
            }
            catch (TransportException e) when (e.Code is not null)
            {
                try
                {
                    await CommandAsync("RSET", [250], ct).ConfigureAwait(false);
                }
                catch (TransportException)
                {
                    // The server's error was probably final.
                }
                errors.Add($" Authenticator \"{keyword}\" returned \"{e.Message}\".");
            }
        }
        if (tried.Count == 0)
            throw new TransportException($"Failed to find an authenticator supported by the SMTP server, which currently supports: \"{string.Join("\", \"", modes)}\".");
        throw new TransportException($"Failed to authenticate on SMTP server with username \"{username}\" using the following authenticators: \"{string.Join("\", \"", tried)}\"." + string.Concat(errors));
    }

    private async Task AuthenticateWithAsync(string keyword, string username, string password, CancellationToken ct)
    {
        switch (keyword)
        {
            case "CRAM-MD5":
                var challenge = await CommandAsync("AUTH CRAM-MD5", [334], ct).ConfigureAwait(false);
                var decoded = Convert.FromBase64String(challenge.Length > 0 ? challenge[0] : string.Empty);
                var digest = Convert.ToHexStringLower(System.Security.Cryptography.HMACMD5.HashData(Encoding.UTF8.GetBytes(password), decoded));
                await CommandAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(username + " " + digest)), [235], ct, log: "[credentials]").ConfigureAwait(false);
                break;
            case "LOGIN":
                await CommandAsync("AUTH LOGIN", [334], ct).ConfigureAwait(false);
                await CommandAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(username)), [334], ct, log: "[username]").ConfigureAwait(false);
                await CommandAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(password)), [235], ct, log: "[password]").ConfigureAwait(false);
                break;
            case "PLAIN":
                // Symfony sends the username as both the authorization and the authentication identity.
                var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + "\0" + username + "\0" + password));
                await CommandAsync("AUTH PLAIN " + token, [235], ct, log: "AUTH PLAIN [credentials]").ConfigureAwait(false);
                break;
            default:
                var bearer = Convert.ToBase64String(Encoding.UTF8.GetBytes("user=" + username + "\u0001auth=Bearer " + password + "\u0001\u0001"));
                await CommandAsync("AUTH XOAUTH2 " + bearer, [235], ct, log: "AUTH XOAUTH2 [credentials]").ConfigureAwait(false);
                break;
        }
    }

    private async Task<string[]> CommandAsync(string command, int[] expected, CancellationToken ct, string? log = null)
    {
        await WriteAsync(command + "\r\n", ct, log).ConfigureAwait(false);
        return await ExpectAsync(expected, ct).ConfigureAwait(false);
    }

    private async Task WriteAsync(string text, CancellationToken ct, string? log = null)
    {
        _debug.Append("> ").Append(log ?? text.TrimEnd()).Append('\n');
        var bytes = Encoding.UTF8.GetBytes(text);
        await TimedAsync(t => _stream!.WriteAsync(bytes, t), ct).ConfigureAwait(false);
        await TimedAsync(t => new ValueTask(_stream!.FlushAsync(t)), ct).ConfigureAwait(false);
    }

    /// <summary>Writes the message in chunks, each with its own timeout, as PHP's <c>fwrite</c> loop does under <c>stream_set_timeout</c>.</summary>
    private async Task WriteDataAsync(string data, CancellationToken ct)
    {
        _debug.Append("> [message]\n");
        var bytes = Encoding.UTF8.GetBytes(data);
        const int Chunk = 8192;
        for (var offset = 0; offset < bytes.Length; offset += Chunk)
        {
            var slice = bytes.AsMemory(offset, Math.Min(Chunk, bytes.Length - offset));
            await TimedAsync(t => _stream!.WriteAsync(slice, t), ct).ConfigureAwait(false);
        }
        await TimedAsync(t => new ValueTask(_stream!.FlushAsync(t)), ct).ConfigureAwait(false);
    }

    /// <summary>The most lines one reply may have; a server that keeps sending <c>250-</c> lines is cut off.</summary>
    private const int MaxReplyLines = 1000;

    /// <summary>
    /// Reads one reply (all its lines) and checks its code. The timeout covers the whole reply, so a server that
    /// sends a line just inside the timeout, again and again, cannot hold the send forever.
    /// </summary>
    private async Task<string[]> ExpectAsync(int[] expected, CancellationToken ct)
    {
        var lines = new List<string>();
        var code = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        while (true)
        {
            if (lines.Count >= MaxReplyLines)
                throw new TransportException($"The SMTP reply has more than {MaxReplyLines} lines.");
            string? line;
            try
            {
                line = await _reader!.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TransportException($"Connection to \"{_options.Host}:{_options.Port}\" timed out.");
            }
            if (line is null)
                throw new TransportException("Connection to the SMTP server was lost.");
            _debug.Append("< ").Append(line).Append('\n');
            if (line.Length < 3 || !int.TryParse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out code))
                throw new TransportException($"Unexpected SMTP reply \"{line}\".");
            lines.Add(line.Length > 4 ? line[4..] : string.Empty);
            if (line.Length == 3 || line[3] != '-')
                break;
        }
        if (!expected.Contains(code))
        {
            throw new TransportException(
                $"Expected response code \"{string.Join("/", expected)}\" but got code \"{code}\", with message \"{code} {string.Join(" ", lines)}\".") { Code = code };
        }
        return [.. lines];
    }

    /// <summary>One read, write or connect, limited by <see cref="SmtpOptions.Timeout"/> (Symfony's per-operation stream timeout).</summary>
    private async ValueTask TimedAsync(Func<CancellationToken, ValueTask> operation, CancellationToken ct)
        => await TimedAsync(async t => { await operation(t).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);

    private async ValueTask<T> TimedAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            return await operation(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TransportException($"Connection to \"{_options.Host}:{_options.Port}\" timed out.");
        }
    }

    /// <summary>Ends the connection politely (<c>QUIT</c>), then closes it.</summary>
    private async Task QuitAsync()
    {
        if (_stream is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await CommandAsync("QUIT", [221], cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TransportException or IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The connection is going away either way.
            }
        }
        Close();
    }

    private void Close()
    {
        _reader?.Dispose();
        _stream?.Dispose();
        _client?.Dispose();
        _reader = null;
        _stream = null;
        _client = null;
        _used = false;
        _sentOnConnection = 0;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await QuitAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        _gate.Dispose();
    }

    public override string ToString() => $"smtp{(ImplicitTls ? "s" : string.Empty)}://{_options.Host}:{_options.Port}";
}
