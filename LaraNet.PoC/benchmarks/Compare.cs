// Run from LaraNet.PoC after building the solution in Release.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "--summarize"))
{
    Console.Error.WriteLine("Usage: dotnet run --file benchmarks/Compare.cs -- <output-directory> [--summarize]");
    return 2;
}

var output = Path.GetFullPath(args[0]);
var summarizeOnly = args.Length == 2;
if (!summarizeOnly)
{
    if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        throw new IOException("Choose a new or empty output directory to avoid overwriting runs.");
    Directory.CreateDirectory(output);
}

var report = new StringBuilder("""
    # Three-way PostgreSQL comparison

    Each cell shows the median and range across three rotations. Ratios divide each
    LaraNet measurement by Minimal API in the same rotation. Allocation deltas
    subtract Minimal API from LaraNet. Absolute allocations are separate medians.

    | Workers | Scenario | LaraNet mode | Throughput | P99 | Extra B/req | B/req, LaraNet / Minimal |
    |---:|---|---|---:|---:|---:|---:|

    """);
string[] hosts = ["minimal", "direct", "helper"];
int[] commands = [1, 1, 2, 5];
foreach (var workers in new[] { 16, 32 })
{
    var runs = new List<JsonElement>();
    for (var rotation = 0; rotation < hosts.Length; rotation++)
    {
        var path = Path.Combine(output, $"comparison-c{workers}-pool32-r{rotation}.txt");
        if (!summarizeOnly)
            await RunAsync(path, workers, rotation);

        const string prefix = "COMPARISON_JSON ";
        var json = File.ReadLines(path).Single(line => line.StartsWith(prefix, StringComparison.Ordinal));
        var run = JsonElement.Parse(json.AsSpan(prefix.Length));
        var order = run.GetProperty("order").EnumerateArray().Select(e => e.GetString());
        if (run.GetProperty("concurrency").GetInt32() != workers ||
            run.GetProperty("dbMaxPoolSize").GetInt32() != 32 ||
            run.GetProperty("warmupSeconds").GetInt32() != 3 ||
            run.GetProperty("durationSeconds").GetInt32() != 8 ||
            run.GetProperty("rotation").GetInt32() != rotation ||
            !order.SequenceEqual(hosts.Skip(rotation).Concat(hosts.Take(rotation))))
            throw new InvalidDataException($"Unexpected configuration or order in {path}.");

        var expected = (runs.Count == 0 ? run : runs[0]).GetProperty("minimal");
        foreach (var host in hosts)
        {
            var rows = run.GetProperty(host);
            if (rows.GetArrayLength() != commands.Length)
                throw new InvalidDataException($"Incomplete measurements for {host} in {path}.");
            for (int i = 0; i < commands.Length; i++)
            {
                var row = rows[i];
                if (row.GetProperty("Errors").GetInt64() != 0 ||
                    row.GetProperty("ConnectionTimeouts").GetInt64() != 0 ||
                    row.GetProperty("CommandsPerRequest").GetDouble() != commands[i] ||
                    row.GetProperty("RequestsPerSec").GetDouble() <= 0 ||
                    row.GetProperty("P99Ms").GetDouble() <= 0 ||
                    row.GetProperty("ScenarioName").GetString() !=
                        expected[i].GetProperty("ScenarioName").GetString())
                    throw new InvalidDataException($"Invalid measurement for {host} in {path}.");
            }
        }
        runs.Add(run);
    }

    for (var i = 0; i < commands.Length; i++)
    {
        var name = runs[0].GetProperty("minimal")[i].GetProperty("ScenarioName").GetString();
        foreach (var host in hosts.Skip(1))
        {
            double[] Values(string mode, string metric) =>
                runs.Select(r => r.GetProperty(mode)[i].GetProperty(metric).GetDouble()).ToArray();
            string Ratio(string metric, double multiplier, string format) =>
                Range(Values(host, metric).Zip(Values("minimal", metric), (a, b) => multiplier * a / b), format);
            var baseline = Values("minimal", "BytesPerRequest");
            var candidate = Values(host, "BytesPerRequest");
            var throughput = Ratio("RequestsPerSec", 100, "0.0'%'");
            var p99 = Ratio("P99Ms", 1, "0.000'×'");
            var delta = Range(candidate.Zip(baseline, (a, b) => a - b), "+0;-0;0");
            report.AppendLine($"| {workers} | {name} | {host} | {throughput} | {p99} | {delta} | {candidate.Order().ElementAt(1):N0} / {baseline.Order().ElementAt(1):N0} |");
        }
    }
}

Console.Write(report);
if (!summarizeOnly)
    File.WriteAllText(Path.Combine(output, "summary.md"), report.ToString());
return 0;

static string Range(IEnumerable<double> observations, string format)
{
    var v = observations.Order().Select(x => x.ToString(format)).ToArray();
    return v[0] == v[2] ? v[1] : $"{v[1]} ({v[0]} to {v[2]})";
}

static async Task RunAsync(string path, int workers, int rotation)
{
    Console.WriteLine($"Measuring {workers} workers, rotation {rotation}. Writing {path}");
    var connection = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
        ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        ArgumentList =
        {
            "benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll",
            "src/PoC.App/bin/Release/net10.0/PoC.App.dll",
            "benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll",
            workers.ToString(), "3", "8", "--suite", "comparison",
            "--rotation", rotation.ToString(), "--db-max-pool-size", "32", "--connection-string", connection
        }
    };
    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start load runner.");
    await process.StandardOutput.BaseStream.CopyToAsync(file);
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"Measurement failed. See {path}.");
}
