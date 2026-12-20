using System.Net;
using System.Net.Sockets;
using System.Text;
using LaraNet.Mail;
using LaraNet.Mail.Mime;
using LaraNet.Mail.Transport;
using Xunit;

namespace LaraNet.Tests;

public sealed class PilotMailM8Tests
{
    [Fact]
    public async Task SmtpTransportPreservesDeterministicMessageIdAndRedactsSecretsInDebugTranscript()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var receivedRaw = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };

            await writer.WriteLineAsync("220 pilot-stub ESMTP");
            var body = new StringBuilder();
            var inData = false;
            while (await reader.ReadLineAsync() is { } line)
            {
                if (inData)
                {
                    if (line == ".")
                    {
                        inData = false;
                        await writer.WriteLineAsync("250 2.0.0 OK queued");
                        receivedRaw.TrySetResult(body.ToString());
                        break;
                    }
                    else
                    {
                        body.AppendLine(line);
                    }
                    continue;
                }

                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250-pilot-stub");
                    await writer.WriteLineAsync("250 AUTH PLAIN");
                }
                else if (line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("235 2.7.0 Authentication successful");
                else if (line.StartsWith("MAIL FROM", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("250 OK");
                else if (line.StartsWith("RCPT TO", StringComparison.OrdinalIgnoreCase))
                    await writer.WriteLineAsync("250 OK");
                else if (line.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    inData = true;
                    await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                }
                else if (line.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
            }
            receivedRaw.TrySetResult(body.ToString());
        });

        await using var transport = new SmtpTransport(new SmtpOptions
        {
            Host = "127.0.0.1",
            Port = port,
            Username = "pilot-user",
            Password = "super-secret-pilot-password",
            AutoTls = false,
            Timeout = 5,
        });

        var eventId = "01950000-0000-7000-8000-000000000042";
        var expectedMessageId = $"evt-{eventId}@pilot.laranet.local";
        var message = new MimeMessage
        {
            Subject = "New post published",
            TextBody = "SENSITIVE-BODY-CONTENT-DO-NOT-LOG",
        };
        message.From.Add(new Address("noreply@pilot.laranet.local", "Publishing"));
        message.To.Add(new Address("reader@pilot.laranet.local"));
        message.MessageId = expectedMessageId;
        message.SetHeader("X-LaraNet-Event-Id", eventId);

        var sent = await transport.SendAsync(message);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        var raw = await receivedRaw.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Deterministic Message-ID and event correlation header delivered intact.
        Assert.Contains($"Message-ID: <{expectedMessageId}>", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"X-LaraNet-Event-Id: {eventId}", raw, StringComparison.OrdinalIgnoreCase);

        // Debug transcript must redact both credentials and email body.
        Assert.DoesNotContain("super-secret-pilot-password", sent.Debug, StringComparison.Ordinal);
        Assert.DoesNotContain("pilot-user", sent.Debug, StringComparison.Ordinal);
        Assert.DoesNotContain("SENSITIVE-BODY-CONTENT-DO-NOT-LOG", sent.Debug, StringComparison.Ordinal);
        Assert.Contains("[message]", sent.Debug, StringComparison.Ordinal);
    }
}
