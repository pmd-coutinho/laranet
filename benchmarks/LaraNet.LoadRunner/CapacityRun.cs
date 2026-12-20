using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

internal static class CapacityRun
{
    public static async Task RunAsync(string[] args)
    {
        var baseUrl = "http://127.0.0.1:8080";
        var durationSeconds = 30.0;
        var offeredRps = 100.0;
        var publishRps = 4.0;
        var concurrency = 128;
        var slugPrefix = $"cap-{Guid.NewGuid():N}"[..12];
        string? summaryOut = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--base-url" when i + 1 < args.Length:
                    baseUrl = args[++i].TrimEnd('/');
                    break;
                case "--duration" when i + 1 < args.Length:
                    durationSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--rps" when i + 1 < args.Length:
                    offeredRps = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--publish-rps" when i + 1 < args.Length:
                    publishRps = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--concurrency" when i + 1 < args.Length:
                    concurrency = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--slug-prefix" when i + 1 < args.Length:
                    slugPrefix = args[++i];
                    break;
                case "--summary-out" when i + 1 < args.Length:
                    summaryOut = args[++i];
                    break;
            }
        }

        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = Math.Max(concurrency * 2, 256),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl),
            Timeout = TimeSpan.FromSeconds(15),
        };

        var slugList = new List<string>(256);
        var slugLock = new object();

        // Seed one published post with a unique slug so reads always succeed.
        var seedSlug = $"{slugPrefix}-seed";
        using (var seedContent = new StringContent(
            JsonSerializer.Serialize(new { slug = seedSlug, title = "Seed", body = "Capacity seed" }),
            Encoding.UTF8,
            "application/json"))
        {
            using var r1 = await client.PostAsync("/api/v1/posts", seedContent);
            if ((int)r1.StatusCode is 200 or 201)
            {
                using var r2 = await client.PostAsync($"/api/v1/posts/{seedSlug}/publish", null);
            }
        }
        slugList.Add(seedSlug);

        // Open-loop slot scheduler: each unit is either a read request or a publish pair (2 HTTP requests).
        var readRps = Math.Max(1.0, offeredRps - (publishRps * 2.0));
        var readIntervalTicks = (long)Math.Max(1, Stopwatch.Frequency / readRps);
        var pubIntervalTicks = publishRps > 0 ? (long)Math.Max(1, Stopwatch.Frequency / publishRps) : long.MaxValue;

        var startTicks = Stopwatch.GetTimestamp();
        var endTicks = startTicks + (long)(durationSeconds * Stopwatch.Frequency);
        var nextReadTicks = startTicks;
        var nextPubTicks = startTicks;

        long total = 0, ok2xx = 0, err4xx = 0, err5xx = 0, connErr = 0, publishesOk = 0;
        long readSeq = 0, postSeq = 0;

        // Per-worker latency lists avoid lock contention at high RPS (schedule-corrected + service time).
        var workerLats = new List<double>[concurrency];
        var workerServiceLats = new List<double>[concurrency];
        var proc = Process.GetCurrentProcess();
        var cpuBefore = proc.TotalProcessorTime;
        var wallBefore = Stopwatch.GetTimestamp();

        var tasks = new Task[concurrency];
        for (var w = 0; w < concurrency; w++)
        {
            var idx = w;
            var lats = new List<double>(4096);
            var svcLats = new List<double>(4096);
            workerLats[idx] = lats;
            workerServiceLats[idx] = svcLats;

            tasks[idx] = Task.Run(async () =>
            {
                while (true)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (now >= endTicks)
                        break;

                    // Decide whether to claim a publish pair or a read slot.
                    var claimedPub = false;
                    long slotTicks;
                    var peekPub = Volatile.Read(ref nextPubTicks);
                    var peekRead = Volatile.Read(ref nextReadTicks);

                    if (publishRps > 0 && peekPub <= peekRead && peekPub < endTicks)
                    {
                        slotTicks = Interlocked.Add(ref nextPubTicks, pubIntervalTicks) - pubIntervalTicks;
                        claimedPub = true;
                    }
                    else
                    {
                        slotTicks = Interlocked.Add(ref nextReadTicks, readIntervalTicks) - readIntervalTicks;
                    }

                    if (slotTicks >= endTicks)
                        break;

                    var waitTicks = slotTicks - Stopwatch.GetTimestamp();
                    if (waitTicks > 0)
                    {
                        var waitMs = (int)(waitTicks * 1000 / Stopwatch.Frequency);
                        if (waitMs >= 1)
                            await Task.Delay(waitMs);
                        else
                            Thread.SpinWait(20);
                    }

                    if (Stopwatch.GetTimestamp() >= endTicks)
                        break;

                    if (claimedPub)
                    {
                        var seq = Interlocked.Increment(ref postSeq);
                        var slug = $"{slugPrefix}-{seq}";
                        var payload = $"{{\"slug\":\"{slug}\",\"title\":\"Cap {seq}\",\"body\":\"Capacity test body {seq}\"}}";
                        var (c1, sched1, svc1) = await SendAsync(client, HttpMethod.Post, "/api/v1/posts", payload, slotTicks);
                        Record(c1, sched1, svc1, false, lats, svcLats);
                        if (c1 == 201)
                        {
                            var pubStart = Stopwatch.GetTimestamp();
                            var (c2, sched2, svc2) = await SendAsync(client, HttpMethod.Post, $"/api/v1/posts/{slug}/publish", null, pubStart);
                            Record(c2, sched2, svc2, true, lats, svcLats);
                            if (c2 == 200)
                            {
                                lock (slugLock)
                                {
                                    if (slugList.Count < 256)
                                        slugList.Add(slug);
                                }
                            }
                        }
                    }
                    else
                    {
                        var seq = Interlocked.Increment(ref readSeq);
                        string path;
                        if ((seq & 1) == 0)
                        {
                            string slug;
                            lock (slugLock)
                                slug = slugList[(int)(seq % slugList.Count)];
                            path = $"/api/v1/published-posts/{slug}";
                        }
                        else
                        {
                            path = "/api/v1/posts?page=1&pageSize=20";
                        }
                        var (c, sched, svc) = await SendAsync(client, HttpMethod.Get, path, null, slotTicks);
                        Record(c, sched, svc, false, lats, svcLats);
                    }
                }
            });
        }

        await Task.WhenAll(tasks);

        var elapsedSec = (Stopwatch.GetTimestamp() - wallBefore) / (double)Stopwatch.Frequency;
        var cpuDeltaSec = (proc.TotalProcessorTime - cpuBefore).TotalSeconds;
        var clientCpuCores = elapsedSec > 0 ? cpuDeltaSec / elapsedSec : 0;

        var allLats = new List<double>((int)Math.Min(total, 5_000_000));
        foreach (var l in workerLats)
            allLats.AddRange(l);
        allLats.Sort();

        var allSvcLats = new List<double>((int)Math.Min(total, 5_000_000));
        foreach (var l in workerServiceLats)
            allSvcLats.AddRange(l);
        allSvcLats.Sort();

        var summary = new
        {
            duration_s = Math.Round(elapsedSec, 3),
            offered_rps = offeredRps,
            offered_publish_rps = publishRps,
            achieved_rps = Math.Round(total / Math.Max(0.001, elapsedSec), 2),
            client_cpu_cores = Math.Round(clientCpuCores, 2),
            latency_mode = "schedule_corrected",
            totals = new
            {
                total,
                ok_2xx = ok2xx,
                err_4xx = err4xx,
                err_5xx = err5xx,
                conn_err = connErr,
                publishes_ok = publishesOk,
            },
            overall_p50_ms = Percentile(allLats, 0.50),
            overall_p95_ms = Percentile(allLats, 0.95),
            overall_p99_ms = Percentile(allLats, 0.99),
            overall_max_ms = allLats.Count > 0 ? Math.Round(allLats[^1], 3) : 0.0,
            service_p50_ms = Percentile(allSvcLats, 0.50),
            service_p95_ms = Percentile(allSvcLats, 0.95),
            service_p99_ms = Percentile(allSvcLats, 0.99),
            service_max_ms = allSvcLats.Count > 0 ? Math.Round(allSvcLats[^1], 3) : 0.0,
        };

        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        if (!string.IsNullOrEmpty(summaryOut))
            await File.WriteAllTextAsync(summaryOut, json + "\n");
        Console.WriteLine(json);

        void Record(int code, double schedMs, double svcMs, bool isPub, List<double> localLats, List<double> localSvcLats)
        {
            Interlocked.Increment(ref total);
            localLats.Add(schedMs);
            localSvcLats.Add(svcMs);
            if (code is >= 200 and < 300)
            {
                Interlocked.Increment(ref ok2xx);
                if (isPub)
                    Interlocked.Increment(ref publishesOk);
            }
            else if (code is >= 400 and < 500)
                Interlocked.Increment(ref err4xx);
            else if (code >= 500)
                Interlocked.Increment(ref err5xx);
            else
                Interlocked.Increment(ref connErr);
        }
    }

    private static async Task<(int StatusCode, double ScheduleCorrectedMs, double ServiceMs)> SendAsync(
        HttpClient client, HttpMethod method, string path, string? jsonBody, long scheduledTicks)
    {
        var t0 = Stopwatch.GetTimestamp();
        var originTicks = scheduledTicks < t0 ? scheduledTicks : t0;
        try
        {
            using var req = new HttpRequestMessage(method, path);
            if (jsonBody is not null)
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            await resp.Content.ReadAsByteArrayAsync();
            var t1 = Stopwatch.GetTimestamp();
            var schedMs = (t1 - originTicks) * 1000.0 / Stopwatch.Frequency;
            var svcMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            return ((int)resp.StatusCode, schedMs, svcMs);
        }
        catch
        {
            var t1 = Stopwatch.GetTimestamp();
            var schedMs = (t1 - originTicks) * 1000.0 / Stopwatch.Frequency;
            var svcMs = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            return (0, schedMs, svcMs);
        }
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
            return 0.0;
        var idx = Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1);
        return Math.Round(sorted[idx], 3);
    }
}
