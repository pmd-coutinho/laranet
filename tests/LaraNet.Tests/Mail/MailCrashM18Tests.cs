using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LaraNet.Tests.Cache;
using Npgsql;
using Publishing.Data;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Mail;

/// <summary>
/// M18: queued mail survives a worker crash. Real <c>queue:work</c> processes (tests/hosts/LaraNet.Mail.WorkerHost) send
/// queued mailables over SMTP to Mailpit and are killed with SIGKILL:
/// <list type="bullet">
/// <item>killed in the middle of a send (the message's DATA is under way, so the server has not accepted it): the
/// server drops the half-sent message, the job is retried after retry_after, and the mail arrives exactly once;</item>
/// <item>killed after the server accepted the message but before the job was deleted: the job is retried and the
/// mail arrives twice. Laravel does the same (the job is deleted only after <c>handle()</c> returns, and SMTP has
/// no way to send a message only once), so the guarantee is at least once.</item>
/// </list>
/// </summary>
public sealed class MailCrashM18Tests(ITestOutputHelper output) : IAsyncLifetime, IDisposable
{
    private PostTestSchema _schema = null!;
    private NpgsqlDataSource _db = null!;
    private readonly List<Process> _processes = [];
    private readonly Mailpit _mailpit = new();

    private static string HostDll
    {
        get
        {
            var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}") ? "Debug" : "Release";
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
                directory = directory.Parent;
            return Path.Combine(directory!.FullName, "tests", "hosts", "LaraNet.Mail.WorkerHost", "bin", configuration, "net10.0", "LaraNet.Mail.WorkerHost.dll");
        }
    }

    public async Task InitializeAsync()
    {
        _schema = await PostTestSchema.CreateAsync(CacheStoreFixture.PostgresConnectionString);
        _db = new NpgsqlDataSourceBuilder(_schema.ConnectionString).Build();
        Assert.Equal(0, await RunToEndAsync(null, "setup"));
    }

    public async Task DisposeAsync()
    {
        foreach (var process in _processes)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            process.Dispose();
        }
        await _db.DisposeAsync();
        await _schema.DisposeAsync();
    }

    public void Dispose() => _mailpit.Dispose();

    private Process Start(Dictionary<string, string>? environment, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["QUEUE_RETRY_AFTER"] = "3" },
        };
        foreach (var (name, value) in environment ?? [])
            info.Environment[name] = value;
        info.ArgumentList.Add(HostDll);
        info.ArgumentList.Add(_schema.ConnectionString);
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Log($"[{process.Id}] {e.Data}"); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log($"[{process.Id}!] {e.Data}"); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes.Add(process);
        return process;
    }

    private void Log(string line)
    {
        try
        {
            output.WriteLine(line);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task<int> RunToEndAsync(Dictionary<string, string>? environment, params string[] args)
    {
        var process = Start(environment, args);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return process.ExitCode;
    }

    private Process Worker(int port, bool crashAfterSend = false)
    {
        var environment = new Dictionary<string, string> { ["MAIL_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (crashAfterSend)
            environment["MAIL_CRASH_AFTER_SEND"] = "1";
        return Start(environment, "queue:work", "database", "--sleep=0.1", "--tries=5");
    }

    private async Task<long> JobsAsync()
    {
        await using var command = _db.CreateCommand("SELECT count(*) FROM jobs");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task A_worker_killed_mid_send_delivers_the_mail_exactly_once()
    {
        var marker = Mailpit.Marker();
        Assert.Equal(0, await RunToEndAsync(null, "dispatch", marker, "1"));

        await using var proxy = HoldingSmtpProxy.Start(Mailpit.SmtpPort);
        var first = Worker(proxy.Port);
        // The worker has sent DATA and the server said go ahead: the message is in flight and not accepted.
        await proxy.Holding.WaitAsync(TimeSpan.FromSeconds(30));
        Kill(first);
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(0, first.ExitCode);
        Assert.Empty(await _mailpit.SearchAsync(marker));
        Assert.Equal(1, await JobsAsync());

        // A new worker takes the job once its reservation passes retry_after.
        var second = Worker(Mailpit.SmtpPort);
        Assert.Single(await _mailpit.WaitForAsync(marker, seconds: 30));
        await WaitUntilAsync(async () => await JobsAsync() == 0, 20, "the job to be deleted");
        await Task.Delay(1500);
        Assert.Single(await _mailpit.SearchAsync(marker));
        Kill(second);
    }

    [Fact]
    public async Task A_worker_killed_after_the_server_accepted_the_mail_delivers_it_again_as_laravel_does()
    {
        var marker = Mailpit.Marker();
        Assert.Equal(0, await RunToEndAsync(null, "dispatch", marker, "1"));
        var first = Worker(Mailpit.SmtpPort, crashAfterSend: true);
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, first.ExitCode);
        Assert.Single(await _mailpit.WaitForAsync(marker));
        Assert.Equal(1, await JobsAsync());

        var second = Worker(Mailpit.SmtpPort);
        Assert.Equal(2, (await _mailpit.WaitForAsync(marker, 2, seconds: 30)).Count);
        await WaitUntilAsync(async () => await JobsAsync() == 0, 20, "the job to be deleted");
        Kill(second);
    }

    [Fact]
    public async Task Several_queued_mails_all_arrive_once_through_a_worker()
    {
        var marker = Mailpit.Marker();
        Assert.Equal(0, await RunToEndAsync(null, "dispatch", marker, "5"));
        var worker = Worker(Mailpit.SmtpPort);
        var messages = await _mailpit.WaitForAsync(marker, 5, seconds: 30);
        await WaitUntilAsync(async () => await JobsAsync() == 0, 20, "the jobs to be deleted");
        Assert.Equal(5, messages.Select(static m => m.GetProperty("Subject").GetString()).Distinct().Count());
        var message = await _mailpit.MessageAsync(messages[0].GetProperty("ID").GetString()!);
        Assert.Contains("View receipt", message.GetProperty("Text").GetString());
        Kill(worker);
    }

    private static void Kill(Process process)
    {
        using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-KILL", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) } })!;
        kill.WaitForExit();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, int seconds, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// A TCP proxy in front of the SMTP server that forwards the conversation until the client starts the message
    /// body (after DATA and the 354 reply), then holds the body back: the send is in the middle when the test kills
    /// the worker, and the server sees the connection drop before the terminating dot.
    /// </summary>
    private sealed class HoldingSmtpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly int _upstream;
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<TcpClient> _clients = [];

        private HoldingSmtpProxy(int upstream)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _upstream = upstream;
        }

        public Task Holding => _holding.Task;

        /// <summary>The port the OS gave the proxy (it binds port 0, so overlapping runs never collide).</summary>
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public static HoldingSmtpProxy Start(int upstream)
        {
            var proxy = new HoldingSmtpProxy(upstream);
            proxy._listener.Start();
            _ = proxy.AcceptAsync();
            return proxy;
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    var server = new TcpClient();
                    await server.ConnectAsync(IPAddress.Loopback, _upstream, _stop.Token);
                    lock (_clients)
                    {
                        _clients.Add(client);
                        _clients.Add(server);
                    }
                    _ = PumpAsync(server.GetStream(), client.GetStream(), hold: false, client, server);
                    _ = PumpAsync(client.GetStream(), server.GetStream(), hold: true, client, server);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
        }

        private async Task PumpAsync(NetworkStream from, NetworkStream to, bool hold, TcpClient client, TcpClient server)
        {
            var buffer = new byte[16384];
            var dataSent = false;
            var holding = false;
            try
            {
                while (true)
                {
                    var read = await from.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                        break;
                    if (holding)
                        continue;
                    // The client sends the body only after the server's 354, so the first chunk after DATA is body.
                    if (hold && dataSent)
                    {
                        holding = true;
                        _holding.TrySetResult();
                        continue;
                    }
                    await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                    if (hold && Encoding.ASCII.GetString(buffer, 0, read).EndsWith("DATA\r\n", StringComparison.Ordinal))
                        dataSent = true;
                }
            }
            catch (Exception)
            {
            }
            client.Close();
            server.Close();
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
                foreach (var c in _clients)
                    c.Dispose();
            _stop.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
