using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LaraNet.Mail;
using LaraNet.Mail.Mime;
using LaraNet.Mail.Transport;
using Xunit;

namespace LaraNet.Tests.Mail;

/// <summary>
/// M18 review fixes in the SMTP client, against a scripted SMTP server on a free loopback port (bound to port 0, so overlapping runs never collide):
/// M1 (no bare CR or LF in DATA: no SMTP smuggling), M3 (the timeout is per read and write, not for the whole send),
/// M4 (after a cancellation the connection is dropped, so the next send gets its own replies) and N4 (Symfony's
/// AUTH order and fallback).
/// </summary>
public sealed class SmtpReviewM18Tests
{
    private static MimeMessage Message(string text = "Hello")
    {
        var message = new MimeMessage { Subject = "Review", TextBody = text };
        message.From.Add(new Address("from@example.com"));
        message.To.Add(new Address("to@example.com"));
        return message;
    }

    private static SmtpTransport Transport(FakeSmtp server, int? timeout = null, string? username = null, string? password = null) => new(new SmtpOptions
    {
        Host = "127.0.0.1",
        Port = server.Port,
        Timeout = timeout,
        Username = username,
        Password = password,
        AutoTls = false,
    });

    [Fact]
    public void DataBody_turns_every_bare_cr_and_lf_into_crlf_before_dot_stuffing()
    {
        var body = SmtpTransport.DataBody("a\n.\r\nMAIL FROM:<x@y>\r.b\r\n.c");
        Assert.Equal("a\r\n..\r\nMAIL FROM:<x@y>\r\n..b\r\n..c\r\n.\r\n", body);
    }

    [Fact]
    public async Task M1_a_body_with_a_bare_lf_dot_crlf_cannot_end_the_data_early()
    {
        await using var server = FakeSmtp.Start();
        await using var transport = Transport(server, timeout: 5);
        // The smuggling payload of CVE-2023-51766 / -51764: <LF>.<CR><LF> then a second transaction. The MIME writer
        // would quoted-printable encode it, so it is handed to the transport as raw text: only DataBody stands between
        // it and the wire.
        var message = Message();
        var raw = "Subject: raw\r\n\r\nfirst\n.\r\nMAIL FROM:<evil@example.com>\r\nRCPT TO:<victim@example.com>\r\nDATA\r\nsmuggled\r\n.\nend\r.\r\n";
        await transport.SendRawAsync(message, SmtpEnvelope.Create(message), raw, CancellationToken.None);
        var data = Assert.Single(server.Data);
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] == '\n')
                Assert.True(i > 0 && data[i - 1] == '\r', $"bare LF at {i}");
            if (data[i] == '\r')
                Assert.True(i + 1 < data.Length && data[i + 1] == '\n', $"bare CR at {i}");
        }
        Assert.Single(server.Commands, static c => c.StartsWith("MAIL FROM", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, static c => c.Contains("evil", StringComparison.Ordinal));
        Assert.Contains("\r\n..\r\nMAIL FROM:<evil@example.com>", data, StringComparison.Ordinal);
    }

    [Fact]
    public async Task V5_a_reply_that_never_ends_times_out()
    {
        // One "250-" line every 300 ms: each line comes within the 1 s timeout, the reply never ends.
        await using var server = FakeSmtp.Start(ehloDrip: TimeSpan.FromMilliseconds(300));
        await using var transport = Transport(server, timeout: 1);
        var started = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Message()));
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task V5_a_reply_with_too_many_lines_is_refused()
    {
        await using var server = FakeSmtp.Start(ehloFlood: 5000);
        await using var transport = Transport(server, timeout: 5);
        var error = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Message()));
        Assert.Contains("more than 1000 lines", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x\r\nMAIL FROM:<a@example.com>")]
    [InlineData("x%0D%0AMAIL%20FROM:%3Ca@example.com%3E")]
    [InlineData("bad host")]
    public void V3_a_local_domain_that_is_not_a_host_name_is_refused(string domain)
    {
        Assert.Throws<ArgumentException>(() => new SmtpTransport(new SmtpOptions { LocalDomain = Uri.UnescapeDataString(domain) }));
        Assert.Throws<ArgumentException>(() => new SmtpTransport(new SmtpOptions { Url = "smtp://127.0.0.1:2525?local_domain=" + Uri.EscapeDataString(Uri.UnescapeDataString(domain)) }));
    }

    [Fact]
    public async Task V3_a_host_name_or_literal_local_domain_is_sent_in_ehlo()
    {
        await using var server = FakeSmtp.Start();
        await using (var transport = new SmtpTransport(new SmtpOptions { Host = "127.0.0.1", Port = server.Port, AutoTls = false, Url = $"smtp://127.0.0.1:{server.Port}?local_domain=mail.example.com" }))
            await transport.SendAsync(Message());
        await using (var transport = new SmtpTransport(new SmtpOptions { Host = "127.0.0.1", Port = server.Port, AutoTls = false, LocalDomain = "[127.0.0.1]" }))
            await transport.SendAsync(Message());
        Assert.Contains("EHLO mail.example.com", server.Commands);
        Assert.Contains("EHLO [127.0.0.1]", server.Commands);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("Yes", true)]
    [InlineData("on", true)]
    [InlineData(" true ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("no", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void V6_booleans_are_read_as_php_filter_validate_bool_reads_them(string? value, bool expected)
    {
        Assert.Equal(expected, SmtpOptions.IsTrue(value));
        Assert.Equal(expected, new SmtpOptions { Url = "smtp://h:25?require_tls=" + Uri.EscapeDataString(value ?? string.Empty) }.Resolve().RequireTls);
    }

    [Fact]
    public async Task M3_the_timeout_limits_each_read_not_the_whole_send()
    {
        // Five replies (EHLO, MAIL, RCPT, DATA and the end of the data) each come after 1 second, so the send takes at
        // least 5 seconds, longer than the 3 second timeout. Each read still has 2 seconds to spare: a 2-core CI runner
        // once made a 700 ms reply miss a 1 second timeout.
        await using var server = FakeSmtp.Start(replyDelay: TimeSpan.FromSeconds(1));
        await using var transport = Transport(server, timeout: 3);
        var started = Stopwatch.StartNew();
        await transport.SendAsync(Message());
        Assert.True(started.Elapsed > TimeSpan.FromSeconds(3), $"the send took {started.Elapsed}, not longer than the timeout");
        Assert.Single(server.Data);
    }

    [Fact]
    public async Task M3_a_server_that_stalls_past_the_timeout_fails_with_a_timeout()
    {
        await using var server = FakeSmtp.Start(dataEndDelay: _ => TimeSpan.FromSeconds(4));
        await using var transport = Transport(server, timeout: 1);
        var error = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Message()));
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task M4_a_send_cancelled_mid_data_drops_the_connection_and_the_next_send_works()
    {
        // On the first connection the reply to the end of DATA comes late; the caller cancels before it.
        await using var server = FakeSmtp.Start(dataEndDelay: connection => connection == 1 ? TimeSpan.FromSeconds(2) : TimeSpan.Zero);
        await using var transport = Transport(server, timeout: 10);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(Message("one"), cancellationToken: cts.Token));

        var sent = await transport.SendAsync(Message("two"));
        Assert.Equal(2, server.Connections);
        // The second send read its own replies: the late "250" of the first message stayed on the dropped connection.
        Assert.Contains("< 250 queued as 2", sent.Debug, StringComparison.Ordinal);
        Assert.Contains("two", server.Data[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task N4_auth_follows_symfony_order_and_falls_back_after_rset()
    {
        // CRAM-MD5 and LOGIN are refused, PLAIN works.
        await using var server = FakeSmtp.Start(auth: "PLAIN LOGIN CRAM-MD5", accept: "PLAIN");
        await using var transport = Transport(server, timeout: 5, username: "user", password: "secret");
        await transport.SendAsync(Message());
        var auth = server.Commands.Where(static c => c.StartsWith("AUTH", StringComparison.Ordinal) || c == "RSET").Select(static c => c.Split(' ')[0] + (c.StartsWith("AUTH", StringComparison.Ordinal) ? " " + c.Split(' ')[1] : string.Empty)).ToArray();
        Assert.Equal(["AUTH CRAM-MD5", "RSET", "AUTH LOGIN", "RSET", "AUTH PLAIN"], auth);
        var plain = server.Commands.Single(static c => c.StartsWith("AUTH PLAIN", StringComparison.Ordinal));
        Assert.Equal("user\0user\0secret", Encoding.UTF8.GetString(Convert.FromBase64String(plain["AUTH PLAIN ".Length..])));
    }

    [Fact]
    public async Task N4_when_every_authenticator_fails_the_error_lists_them_as_symfony_does()
    {
        await using var server = FakeSmtp.Start(auth: "LOGIN PLAIN", accept: "");
        await using var transport = Transport(server, timeout: 5, username: "user", password: "secret");
        var error = await Assert.ThrowsAsync<TransportException>(() => transport.SendAsync(Message()));
        Assert.StartsWith("Failed to authenticate on SMTP server with username \"user\" using the following authenticators: \"LOGIN\", \"PLAIN\".", error.Message, StringComparison.Ordinal);
        Assert.Contains("Authenticator \"LOGIN\" returned", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A small SMTP server: replies to the commands, keeps what it got, and can be told to answer slowly.</summary>
    private sealed class FakeSmtp : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _sessions = [];
        private readonly TimeSpan _replyDelay;
        private readonly Func<int, TimeSpan> _dataEndDelay;
        private readonly string? _auth;
        private readonly string _accept;
        private readonly TimeSpan _ehloDrip;
        private readonly int _ehloFlood;
        private readonly Task _accepting;
        private int _connections;

        private FakeSmtp(TimeSpan replyDelay, Func<int, TimeSpan>? dataEndDelay, string? auth, string accept, TimeSpan ehloDrip, int ehloFlood)
        {
            _ehloDrip = ehloDrip;
            _ehloFlood = ehloFlood;
            _replyDelay = replyDelay;
            _dataEndDelay = dataEndDelay ?? (_ => TimeSpan.Zero);
            _auth = auth;
            _accept = accept;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync();
        }

        public static FakeSmtp Start(TimeSpan replyDelay = default, Func<int, TimeSpan>? dataEndDelay = null, string? auth = null, string accept = "", TimeSpan ehloDrip = default, int ehloFlood = 0)
            => new(replyDelay, dataEndDelay, auth, accept, ehloDrip, ehloFlood);

        /// <summary>The port the OS gave the listener.</summary>
        public int Port { get; }

        public List<string> Commands { get; } = [];

        public List<string> Data { get; } = [];

        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var connection = Interlocked.Increment(ref _connections);
                    lock (_sessions)
                        _sessions.Add(SessionAsync(client, connection));
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task SessionAsync(TcpClient client, int connection)
        {
            using var _ = client;
            var stream = client.GetStream();
            var reader = new LineReader(stream);
            var ct = _stop.Token;
            async Task Reply(string text, TimeSpan? delay = null)
            {
                var wait = delay ?? _replyDelay;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, ct);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n"), ct);
            }
            try
            {
                await Reply("220 fake ESMTP", TimeSpan.Zero);
                var messages = 0;
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    lock (Commands)
                        Commands.Add(line);
                    var verb = line.Split(' ')[0].ToUpperInvariant();
                    switch (verb)
                    {
                        case "EHLO" when _ehloDrip > TimeSpan.Zero:
                            while (true)
                                await Reply("250-still going", _ehloDrip);
                        case "EHLO" when _ehloFlood > 0:
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("250-more\r\n", _ehloFlood)) + "250 done\r\n"), ct);
                            break;
                        case "EHLO":
                            await Reply(_auth is null ? "250 fake" : "250-fake\r\n250 AUTH " + _auth);
                            break;
                        case "AUTH":
                            var mechanism = line.Split(' ')[1].ToUpperInvariant();
                            var ok = _accept.Split(' ').Contains(mechanism);
                            if (mechanism == "CRAM-MD5")
                            {
                                await Reply("334 " + Convert.ToBase64String(Encoding.ASCII.GetBytes("<1.2@fake>")));
                                Commands.Add(await reader.ReadLineAsync(ct) ?? string.Empty);
                            }
                            else if (mechanism == "LOGIN")
                            {
                                await Reply("334 VXNlcm5hbWU6");
                                Commands.Add(await reader.ReadLineAsync(ct) ?? string.Empty);
                                await Reply("334 UGFzc3dvcmQ6");
                                Commands.Add(await reader.ReadLineAsync(ct) ?? string.Empty);
                            }
                            await Reply(ok ? "235 ok" : "535 5.7.8 refused");
                            break;
                        case "DATA":
                            await Reply("354 go ahead");
                            var data = await reader.ReadDataAsync(ct);
                            lock (Data)
                                Data.Add(data);
                            await Reply("250 queued as " + connection + (++messages > 1 ? "." + messages : string.Empty), _dataEndDelay(connection) + _replyDelay);
                            break;
                        case "QUIT":
                            await Reply("221 bye");
                            return;
                        default:
                            await Reply("250 ok");
                            break;
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            Task[] sessions;
            lock (_sessions)
                sessions = [.. _sessions];
            await Task.WhenAll(sessions);
            _stop.Dispose();
        }
    }

    /// <summary>Reads CRLF lines and the DATA section byte for byte (bare CR and LF are kept as they came).</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _start;
        private int _end;

        private async Task<int> NextAsync(CancellationToken ct)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await stream.ReadAsync(_buffer, ct);
                if (_end == 0)
                    return -1;
            }
            return _buffer[_start++];
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var bytes = new List<byte>();
            while (true)
            {
                var b = await NextAsync(ct);
                if (b < 0)
                    return null;
                bytes.Add((byte)b);
                if (bytes.Count >= 2 && bytes[^2] == '\r' && bytes[^1] == '\n')
                    return Encoding.UTF8.GetString([.. bytes[..^2]]);
            }
        }

        /// <summary>Everything up to the strict <c>CRLF.CRLF</c> terminator, without it.</summary>
        public async Task<string> ReadDataAsync(CancellationToken ct)
        {
            var bytes = new List<byte> { (byte)'\r', (byte)'\n' };
            while (true)
            {
                var b = await NextAsync(ct);
                if (b < 0)
                    throw new IOException("connection closed in DATA");
                bytes.Add((byte)b);
                if (bytes.Count >= 5 && bytes[^5] == '\r' && bytes[^4] == '\n' && bytes[^3] == '.' && bytes[^2] == '\r' && bytes[^1] == '\n')
                    return Encoding.UTF8.GetString([.. bytes[2..^3]]);
            }
        }
    }
}
