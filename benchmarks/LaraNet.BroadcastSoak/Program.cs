using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting.Server;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

if (args is ["host", var portText])
{
    // LaraNet's standalone server (the equivalent of reverb:start) with app 1001 of conformance/laravel-reverb.
    var options = new BroadcastServerOptions();
    options.Apps.Add(new BroadcastApplication { Id = "1001", Key = "test-key", Secret = "test-secret" });
    await using var host = new BroadcastServerHost(new BroadcastServer(options));
    await host.StartAsync(int.Parse(portText, CultureInfo.InvariantCulture), IPAddress.Loopback);
    Console.WriteLine($"ready {host.Port} pid {Environment.ProcessId} gc {(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")}");
    // One stats line every STATS_SECONDS (default 10): allocation and GC state next to the server's own counters, so a
    // soak's per-event and per-delivery allocation can be read from the server log. P5 added the heap after the last GC,
    // fragmentation, the JIT's compiled methods, IL bytes and time, and the thread pool's thread count. STATS_THREADS=1
    // adds the process's thread count: reading it allocates about 17 KB a line, which would count in alloc, so it is
    // off by default.
    var statsSeconds = int.TryParse(Environment.GetEnvironmentVariable("STATS_SECONDS"), out var s) ? s : 10;
    var statsThreads = Environment.GetEnvironmentVariable("STATS_THREADS") == "1";
    using var stats = new Timer(_ =>
    {
        var d = host.Server.Diagnostics;
        var info = GC.GetGCMemoryInfo();
        Console.WriteLine($"stats utc={DateTimeOffset.UtcNow:O} alloc={GC.GetTotalAllocatedBytes(precise: true)} received={d.MessagesReceived} delivered={d.MessagesDelivered} " +
            $"gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)} heap={GC.GetTotalMemory(false)} " +
            $"committed={info.TotalCommittedBytes} ws={Environment.WorkingSet} " +
            $"heapAfterGc={info.HeapSizeBytes} frag={info.FragmentedBytes} jitMethods={System.Runtime.JitInfo.GetCompiledMethodCount()} " +
            $"jitIl={System.Runtime.JitInfo.GetCompiledILBytes()} jitMs={System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} " +
            $"poolThreads={ThreadPool.ThreadCount}" + (statsThreads ? $" threads={ProcessThreads()}" : ""));
    }, null, TimeSpan.FromSeconds(statsSeconds), TimeSpan.FromSeconds(statsSeconds));
    static int ProcessThreads()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.Threads.Count;
    }
    var stop = new TaskCompletionSource();
    using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
    using var intr = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
    await stop.Task;
    await host.StopAsync();
    return 0;
}

if (args is not ["soak", ..])
{
    Console.Error.WriteLine("usage: host <port> | soak --target 127.0.0.1:PORT --pid PID --sockets N --channels C --rate R --minutes M --out FILE --label NAME");
    return 2;
}

var opt = Soak.Options.Parse(args[1..]);
return await new Soak(opt).RunAsync();

sealed class Soak(Soak.Options o)
{
    public sealed record Options(string Target, int Pid, int Sockets, int Channels, double Rate, double Minutes, string Out, string Label,
        string AppId, string Key, string Secret, int SampleSeconds)
    {
        public static Options Parse(string[] a)
        {
            string Get(string name, string? def = null)
            {
                var i = Array.IndexOf(a, "--" + name);
                return i >= 0 && i + 1 < a.Length ? a[i + 1] : def ?? throw new ArgumentException("missing --" + name);
            }
            return new(Get("target"), int.Parse(Get("pid")), int.Parse(Get("sockets", "1000")), int.Parse(Get("channels", "10")),
                double.Parse(Get("rate", "10")), double.Parse(Get("minutes", "30")), Get("out"), Get("label"),
                Get("app-id", "1001"), Get("key", "test-key"), Get("secret", "test-secret"), int.Parse(Get("sample-seconds", "60")));
        }
    }

    private readonly object _gate = new();
    private List<double> _window = new(65536);
    private readonly List<double> _all = new(1 << 20);
    private long _received, _expected, _triggerErrors, _closed, _pings, _parseErrors;
    private readonly long[] _sentAt = new long[1 << 20];
    private readonly HttpClient _http = new() { BaseAddress = null, Timeout = TimeSpan.FromSeconds(10) };
    private StreamWriter _out = null!;
    private readonly CancellationTokenSource _stop = new();

    public async Task<int> RunAsync()
    {
        _out = new StreamWriter(o.Out, append: false) { AutoFlush = true };
        Write(new JsonObject { ["phase"] = "start", ["label"] = o.Label, ["sockets"] = o.Sockets, ["channels"] = o.Channels,
            ["rate"] = o.Rate, ["minutes"] = o.Minutes, ["utc"] = DateTimeOffset.UtcNow.ToString("O"), ["cpus"] = Environment.ProcessorCount });

        await Task.Delay(5000);
        var idle = Proc.Sample(o.Pid);
        Write(new JsonObject { ["phase"] = "idle", ["rss_kb"] = idle.RssKb, ["cpu_s"] = idle.CpuSeconds });

        var sockets = new List<ClientWebSocket>(o.Sockets);
        var receivers = new List<Task>(o.Sockets);
        var connectWatch = Stopwatch.StartNew();
        using (var gate = new SemaphoreSlim(50))
        {
            var connects = Enumerable.Range(0, o.Sockets).Select(async i =>
            {
                await gate.WaitAsync();
                try { return await ConnectAsync(i); }
                finally { gate.Release(); }
            }).ToArray();
            foreach (var (ws, receive) in await Task.WhenAll(connects))
            {
                sockets.Add(ws);
                receivers.Add(receive);
            }
        }
        Write(new JsonObject { ["phase"] = "connected", ["sockets"] = sockets.Count, ["seconds"] = connectWatch.Elapsed.TotalSeconds });

        // Settle, then the connected baseline.
        await Task.Delay(30_000);
        var connected = Proc.Sample(o.Pid);
        Write(new JsonObject { ["phase"] = "settled", ["rss_kb"] = connected.RssKb, ["cpu_s"] = connected.CpuSeconds,
            ["rss_per_connection_b"] = (connected.RssKb - idle.RssKb) * 1024.0 / o.Sockets });

        var trigger = Task.Run(TriggerLoopAsync);
        var start = Stopwatch.StartNew();
        var last = connected;
        var sample = 0;
        while (start.Elapsed.TotalMinutes < o.Minutes)
        {
            await Task.Delay(TimeSpan.FromSeconds(o.SampleSeconds));
            List<double> window;
            lock (_gate) { window = _window; _window = new List<double>(65536); }
            var now = Proc.Sample(o.Pid);
            window.Sort();
            Write(new JsonObject
            {
                ["phase"] = "sample", ["n"] = ++sample, ["minute"] = Math.Round(start.Elapsed.TotalMinutes, 2),
                ["rss_kb"] = now.RssKb, ["rss_per_connection_b"] = (now.RssKb - idle.RssKb) * 1024.0 / o.Sockets,
                ["cpu_pct"] = Math.Round((now.CpuSeconds - last.CpuSeconds) / o.SampleSeconds * 100, 1),
                ["delivered"] = window.Count, ["p50_ms"] = Pct(window, 0.50), ["p99_ms"] = Pct(window, 0.99), ["max_ms"] = window.Count > 0 ? Math.Round(window[^1], 3) : null,
                ["received_total"] = Interlocked.Read(ref _received), ["expected_total"] = Interlocked.Read(ref _expected),
                ["trigger_errors"] = Interlocked.Read(ref _triggerErrors), ["closed"] = Interlocked.Read(ref _closed),
                ["pings"] = Interlocked.Read(ref _pings), ["parse_errors"] = Interlocked.Read(ref _parseErrors),
            });
            last = now;
        }
        _stop.Cancel();
        await trigger;
        await Task.Delay(2000); // in-flight deliveries
        var end = Proc.Sample(o.Pid);
        List<double> all;
        lock (_gate) { all = [.. _all]; }
        all.Sort();
        Write(new JsonObject
        {
            ["phase"] = "summary", ["label"] = o.Label, ["sockets"] = o.Sockets, ["minutes"] = o.Minutes,
            ["idle_rss_kb"] = idle.RssKb, ["settled_rss_kb"] = connected.RssKb, ["end_rss_kb"] = end.RssKb,
            ["rss_per_connection_settled_b"] = (connected.RssKb - idle.RssKb) * 1024.0 / o.Sockets,
            ["rss_per_connection_end_b"] = (end.RssKb - idle.RssKb) * 1024.0 / o.Sockets,
            ["delivered"] = all.Count, ["received_total"] = Interlocked.Read(ref _received), ["expected_total"] = Interlocked.Read(ref _expected),
            ["p50_ms"] = Pct(all, 0.50), ["p90_ms"] = Pct(all, 0.90), ["p99_ms"] = Pct(all, 0.99), ["p999_ms"] = Pct(all, 0.999), ["max_ms"] = all.Count > 0 ? all[^1] : null,
            ["trigger_errors"] = Interlocked.Read(ref _triggerErrors), ["closed"] = Interlocked.Read(ref _closed),
            ["server_cpu_s"] = end.CpuSeconds - connected.CpuSeconds,
        });
        foreach (var ws in sockets)
        {
            try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
        }
        return 0;
    }

    private static double? Pct(List<double> sorted, double p)
        => sorted.Count == 0 ? null : Math.Round(sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)], 3);

    private void Write(JsonObject line) { lock (_out) _out.WriteLine(line.ToJsonString()); Console.WriteLine(line.ToJsonString()); }

    private async Task<(ClientWebSocket, Task)> ConnectAsync(int i)
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://{o.Target}/app/{o.Key}?protocol=7&client=js&version=8.4.0&flash=false"), CancellationToken.None);
        var buffer = new byte[16384];
        var established = await ReceiveTextAsync(ws, buffer);
        if (!established.Contains("pusher:connection_established", StringComparison.Ordinal))
            throw new InvalidOperationException("socket " + i + ": " + established);
        var channel = "soak-" + (i % o.Channels);
        await SendAsync(ws, $"{{\"event\":\"pusher:subscribe\",\"data\":{{\"channel\":\"{channel}\"}}}}");
        var ok = await ReceiveTextAsync(ws, buffer);
        if (!ok.Contains("subscription_succeeded", StringComparison.Ordinal))
            throw new InvalidOperationException("socket " + i + ": " + ok);
        return (ws, Task.Run(() => ReceiveLoopAsync(ws, buffer)));
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, byte[] buffer)
    {
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var text = await ReceiveTextAsync(ws, buffer);
                var at = Stopwatch.GetTimestamp();
                if (text.Length == 0) break;
                if (text.Contains("\"pusher:ping\"", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _pings);
                    await SendAsync(ws, "{\"event\":\"pusher:pong\",\"data\":{}}");
                    continue;
                }
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.GetProperty("event").GetString() != "soak") continue;
                    var data = doc.RootElement.GetProperty("data").GetString()!;
                    var seq = JsonDocument.Parse(data).RootElement.GetProperty("seq").GetInt32();
                    var ms = Stopwatch.GetElapsedTime(Volatile.Read(ref _sentAt[seq % _sentAt.Length]), at).TotalMilliseconds;
                    Interlocked.Increment(ref _received);
                    lock (_gate) { _window.Add(ms); _all.Add(ms); }
                }
                catch { Interlocked.Increment(ref _parseErrors); }
            }
        }
        catch { }
        Interlocked.Increment(ref _closed);
    }

    private async Task TriggerLoopAsync()
    {
        var perSocketChannel = o.Sockets / o.Channels;
        var interval = TimeSpan.FromSeconds(1 / o.Rate);
        var next = Stopwatch.GetTimestamp();
        var seq = 0;
        while (!_stop.IsCancellationRequested)
        {
            var channel = "soak-" + (seq % o.Channels);
            var subscribers = o.Sockets / o.Channels + (seq % o.Channels < o.Sockets % o.Channels ? 1 : 0);
            var body = JsonSerializer.Serialize(new { name = "soak", channels = new[] { channel }, data = $"{{\"seq\":{seq}}}" });
            _sentAt[seq % _sentAt.Length] = Stopwatch.GetTimestamp();
            Interlocked.Add(ref _expected, subscribers);
            try
            {
                using var response = await _http.PostAsync(SignedUrl("POST", $"/apps/{o.AppId}/events", body),
                    new StringContent(body, Encoding.UTF8, "application/json"));
                if (!response.IsSuccessStatusCode) Interlocked.Increment(ref _triggerErrors);
            }
            catch { Interlocked.Increment(ref _triggerErrors); }
            seq++;
            next += (long)(interval.TotalSeconds * Stopwatch.Frequency);
            var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), next);
            if (wait > TimeSpan.Zero) await Task.Delay(wait);
        }
    }

    private string SignedUrl(string method, string path, string body)
    {
        var md5 = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(body)));
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var query = $"auth_key={o.Key}&auth_timestamp={ts}&auth_version=1.0&body_md5={md5}";
        var sig = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(o.Secret), Encoding.UTF8.GetBytes($"{method}\n{path}\n{query}")));
        return $"http://{o.Target}{path}?{query}&auth_signature={sig}";
    }

    private static Task SendAsync(ClientWebSocket ws, string text)
        => ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws, byte[] buffer)
    {
        var count = 0;
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer.AsMemory(count), CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) return "";
            count += r.Count;
            if (r.EndOfMessage) return Encoding.UTF8.GetString(buffer, 0, count);
            if (count == buffer.Length) throw new InvalidOperationException("message too large");
        }
    }
}

static class Proc
{
    public readonly record struct Snapshot(long RssKb, double CpuSeconds);

    /// <summary>
    /// RSS of the process (VmRSS on Linux, <c>ps -o rss</c> on macOS, which has no /proc), and utime+stime in seconds.
    /// </summary>
    public static Snapshot Sample(int pid)
    {
        if (!OperatingSystem.IsLinux())
            return SamplePs(pid);
        long rss = 0;
        foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                rss = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        var ticks = long.Parse(fields[11]) + long.Parse(fields[12]);
        return new Snapshot(rss, ticks / 100.0);
    }

    /// <summary>macOS: "ps -o rss=,time=" gives RSS in KB and CPU time as [hh:]mm:ss.cc.</summary>
    private static Snapshot SamplePs(int pid)
    {
        using var ps = Process.Start(new ProcessStartInfo("ps", $"-o rss=,time= -p {pid}") { RedirectStandardOutput = true })!;
        var parts = ps.StandardOutput.ReadToEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ps.WaitForExit();
        var cpu = 0.0;
        foreach (var piece in parts[1].Split(':'))
            cpu = cpu * 60 + double.Parse(piece, CultureInfo.InvariantCulture);
        return new Snapshot(long.Parse(parts[0], CultureInfo.InvariantCulture), cpu);
    }
}
