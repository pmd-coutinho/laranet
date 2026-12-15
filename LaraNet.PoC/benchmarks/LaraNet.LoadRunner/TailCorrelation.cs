using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Npgsql;

// M3 retest: relate slow requests to database timings in the same measured window.
// Request starts and command completions use Stopwatch timestamps (CLOCK_MONOTONIC on Linux),
// which are comparable across the runner and host processes on one machine.
internal sealed record TailCorrelation(
    long Requests,
    double SlowThresholdMs,
    int SlowRequests,
    double P999Ms,
    double MaxMs,
    long Commands,
    long DroppedCommands,
    double CommandP50Ms,
    double CommandP99Ms,
    double CommandP999Ms,
    double CommandMaxMs,
    int Probes,
    double ProbeP50Ms,
    double ProbeP99Ms,
    double ProbeMaxMs,
    double SlowCommandDominatedShare,
    double BaselineCommandDominatedShare,
    double SlowMedianMaxCommandMs,
    double BaselineMedianMaxCommandMs,
    double SlowMedianOverlappingProbeMs,
    double BaselineMedianOverlappingProbeMs,
    int Bins,
    double BinSpearmanCommandP99,
    double BinSpearmanProbeMax)
{
    private static readonly double NsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"tail: slow>={SlowThresholdMs:F2}ms n={SlowRequests} P99.9={P999Ms:F2} max={MaxMs:F2} | " +
        $"cmd n={Commands} dropped={DroppedCommands} P50={CommandP50Ms:F2} P99={CommandP99Ms:F2} P99.9={CommandP999Ms:F2} max={CommandMaxMs:F2} | " +
        $"commit probe n={Probes} P50={ProbeP50Ms:F2} P99={ProbeP99Ms:F2} max={ProbeMaxMs:F2} | " +
        $"cmd>=half latency: slow {SlowCommandDominatedShare:P1} vs all {BaselineCommandDominatedShare:P1} | " +
        $"max contained cmd median: slow {SlowMedianMaxCommandMs:F2} vs all {BaselineMedianMaxCommandMs:F2} ms | " +
        $"overlapping probe median: slow {SlowMedianOverlappingProbeMs:F2} vs all {BaselineMedianOverlappingProbeMs:F2} ms | " +
        $"250ms bins={Bins} rho(reqP99,cmdP99)={BinSpearmanCommandP99:F2} rho(reqP99,probeMax)={BinSpearmanProbeMax:F2}");

    public static async Task<long> FlushCommandTraceAsync(HttpClient client, string label)
    {
        var text = await client.GetStringAsync("/_diagnostics/db/trace");
        var parts = text.Split(' ');
        if (parts.Length != 2 || !long.TryParse(parts[1], out var dropped))
            throw new InvalidOperationException($"{label}: command trace unavailable ({text}).");
        return dropped;
    }

    public static TailCorrelation Analyze(
        ConcurrentBag<(long[] Starts, double[] LatenciesUs)> timeline,
        string commandTracePath,
        long droppedCommands,
        (long Start, long DurationNs)[] probes,
        string traceDir,
        string host)
    {
        // Requests: start tick and latency in ns.
        var requests = timeline.SelectMany(w => w.Starts.Zip(w.LatenciesUs, (s, l) => (Start: s, Ns: (long)(l * 1000)))).ToArray();
        Array.Sort(requests, static (a, b) => a.Start.CompareTo(b.Start));
        var latencies = requests.Select(r => r.Ns).Order().ToArray();
        var threshold = Percentile(latencies, 0.99);

        // Commands: [start, end] in ticks plus duration in ns.
        var bytes = File.ReadAllBytes(commandTracePath);
        var commands = new (long Start, long End, long Ns)[bytes.Length / 16];
        for (var i = 0; i < commands.Length; i++)
        {
            var end = BitConverter.ToInt64(bytes, i * 16);
            var ns = BitConverter.ToInt64(bytes, i * 16 + 8);
            commands[i] = (end - (long)(ns / NsPerTick), end, ns);
        }
        Array.Sort(commands, static (a, b) => a.Start.CompareTo(b.Start));
        var commandNs = commands.Select(c => c.Ns).Order().ToArray();
        var probeNs = probes.Select(p => p.DurationNs).Order().ToArray();

        WriteRaw(Path.Combine(traceDir, $"{host}-requests.bin"), requests.Select(r => (r.Start, r.Ns)));
        WriteRaw(Path.Combine(traceDir, $"{host}-probe.bin"), probes.Select(p => (p.Start, p.DurationNs)));

        var slow = requests.Where(r => r.Ns >= threshold).ToArray();
        var stride = Math.Max(1, requests.Length / 2000);
        var baseline = requests.Where((_, i) => i % stride == 0).ToArray();

        (double Share, double MedianMaxMs, double MedianProbeMs) Contained((long Start, long Ns)[] set)
        {
            var dominated = 0;
            var maxima = new List<double>(set.Length);
            var probeMaxima = new List<double>();
            foreach (var r in set)
            {
                var end = r.Start + (long)(r.Ns / NsPerTick);
                long max = 0;
                for (var i = LowerBound(commands, r.Start); i < commands.Length && commands[i].Start <= end; i++)
                    if (commands[i].End <= end && commands[i].Ns > max)
                        max = commands[i].Ns;
                if (max * 2 >= r.Ns) dominated++;
                maxima.Add(max / 1e6);

                long probeMax = -1;
                foreach (var p in probes)
                    if (p.Start <= end && p.Start + (long)(p.DurationNs / NsPerTick) >= r.Start && p.DurationNs > probeMax)
                        probeMax = p.DurationNs;
                if (probeMax >= 0) probeMaxima.Add(probeMax / 1e6);
            }
            return (set.Length == 0 ? 0 : (double)dominated / set.Length, Median(maxima), Median(probeMaxima));
        }

        var slowStats = Contained(slow.Select(r => (r.Start, r.Ns)).ToArray());
        var baseStats = Contained(baseline.Select(r => (r.Start, r.Ns)).ToArray());

        // 250 ms bins by request start: request P99 against command P99 and slowest commit probe.
        var binTicks = (long)(250_000_000 / NsPerTick);
        var origin = requests.Length > 0 ? requests[0].Start : 0;
        var reqBins = requests.GroupBy(r => (r.Start - origin) / binTicks).ToDictionary(g => g.Key, g => g.Select(r => r.Ns).Order().ToArray());
        var cmdBins = commands.GroupBy(c => (c.Start - origin) / binTicks).ToDictionary(g => g.Key, g => g.Select(c => c.Ns).Order().ToArray());
        var probeBins = probes.GroupBy(p => (p.Start - origin) / binTicks).ToDictionary(g => g.Key, g => g.Max(p => p.DurationNs));
        var bins = reqBins.Where(b => b.Value.Length >= 50 && cmdBins.ContainsKey(b.Key) && probeBins.ContainsKey(b.Key))
            .Select(b => (Req: (double)Percentile(b.Value, 0.99), Cmd: (double)Percentile(cmdBins[b.Key], 0.99), Probe: (double)probeBins[b.Key]))
            .ToArray();

        return new TailCorrelation(
            requests.Length, threshold / 1e6, slow.Length,
            Percentile(latencies, 0.999) / 1e6, latencies.Length == 0 ? 0 : latencies[^1] / 1e6,
            commands.Length, droppedCommands,
            Percentile(commandNs, 0.50) / 1e6, Percentile(commandNs, 0.99) / 1e6, Percentile(commandNs, 0.999) / 1e6,
            commandNs.Length == 0 ? 0 : commandNs[^1] / 1e6,
            probes.Length, Percentile(probeNs, 0.50) / 1e6, Percentile(probeNs, 0.99) / 1e6,
            probeNs.Length == 0 ? 0 : probeNs[^1] / 1e6,
            slowStats.Share, baseStats.Share, slowStats.MedianMaxMs, baseStats.MedianMaxMs,
            slowStats.MedianProbeMs, baseStats.MedianProbeMs,
            bins.Length,
            Spearman(bins.Select(b => b.Req).ToArray(), bins.Select(b => b.Cmd).ToArray()),
            Spearman(bins.Select(b => b.Req).ToArray(), bins.Select(b => b.Probe).ToArray()));
    }

    private static int LowerBound((long Start, long End, long Ns)[] commands, long start)
    {
        int lo = 0, hi = commands.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (commands[mid].Start < start) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static long Percentile(long[] sorted, double p) =>
        sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        return (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    }

    private static double Spearman(double[] x, double[] y)
    {
        if (x.Length < 3) return double.NaN;
        double[] Rank(double[] v)
        {
            var order = Enumerable.Range(0, v.Length).OrderBy(i => v[i]).ToArray();
            var ranks = new double[v.Length];
            for (var i = 0; i < order.Length;)
            {
                var j = i;
                while (j + 1 < order.Length && v[order[j + 1]] == v[order[i]]) j++;
                for (var k = i; k <= j; k++) ranks[order[k]] = (i + j) / 2.0;
                i = j + 1;
            }
            return ranks;
        }
        var rx = Rank(x);
        var ry = Rank(y);
        double mx = rx.Average(), my = ry.Average(), sxy = 0, sxx = 0, syy = 0;
        for (var i = 0; i < rx.Length; i++)
        {
            sxy += (rx[i] - mx) * (ry[i] - my);
            sxx += (rx[i] - mx) * (rx[i] - mx);
            syy += (ry[i] - my) * (ry[i] - my);
        }
        return sxx == 0 || syy == 0 ? double.NaN : sxy / Math.Sqrt(sxx * syy);
    }

    private static void WriteRaw(string path, IEnumerable<(long A, long B)> rows)
    {
        using var writer = new BinaryWriter(File.Create(path));
        foreach (var (a, b) in rows)
        {
            writer.Write(a);
            writer.Write(b);
        }
    }
}

// Samples commit latency on its own unpooled connection: one autocommit INSERT into a logged
// table every 20 ms. Each sample includes the WAL flush, which Npgsql's command metric omits
// for COMMIT. The extra 50 commits/s are the same for every host.
internal sealed class CommitProbe
{
    private readonly NpgsqlConnection _connection;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(long Start, long DurationNs)> _samples = new(4096);
    private Task? _loop;

    private CommitProbe(NpgsqlConnection connection) => _connection = connection;

    public static async Task<CommitProbe> StartAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var create = new NpgsqlCommand(
            "CREATE TABLE IF NOT EXISTS commit_probe (id bigserial PRIMARY KEY, at timestamptz NOT NULL DEFAULT now())", connection))
            await create.ExecuteNonQueryAsync();
        var probe = new CommitProbe(connection);
        probe._loop = probe.RunAsync();
        return probe;
    }

    private async Task RunAsync()
    {
        await using var insert = new NpgsqlCommand("INSERT INTO commit_probe DEFAULT VALUES", _connection);
        var nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
        while (!_stop.IsCancellationRequested)
        {
            var start = Stopwatch.GetTimestamp();
            await insert.ExecuteNonQueryAsync();
            _samples.Add((start, (long)((Stopwatch.GetTimestamp() - start) * nsPerTick)));
            try { await Task.Delay(20, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    public async Task<(long Start, long DurationNs)[]> StopAsync()
    {
        _stop.Cancel();
        await _loop!;
        await _connection.DisposeAsync();
        return _samples.ToArray();
    }
}
