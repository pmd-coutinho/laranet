// Run from the repository root after building the solution in Release.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var summarizeOnly = args.Contains("--summarize");
var options = args.Skip(1).Where(arg => arg != "--summarize").ToArray();
if (args.Length == 0 || args[0].StartsWith("--") ||
    (options.Length != 0 && options is not ["--balance", "16" or "32"]))
{
    Console.Error.WriteLine("Usage: dotnet run --file benchmarks/Compare.cs -- <directory> [--balance 16|32] [--summarize]");
    return 2;
}

var output = Path.GetFullPath(args[0]);
var balance = options.Length == 2;
int[] loads = balance ? [int.Parse(options[1])] : [16, 32];
if (!summarizeOnly && !balance)
{
    if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        throw new IOException("Choose a new or empty output directory to avoid overwriting runs.");
    Directory.CreateDirectory(output);
}

var rotationCount = balance ? 6 : 3;
var report = new StringBuilder($"""
    # Three-way PostgreSQL comparison

    Each ratio and delta shows the median and range across {rotationCount} rotations. Ratios divide each
    LaraNet measurement by Minimal API in the same rotation. Allocation deltas
    subtract Minimal API from LaraNet. Absolute allocations are separate medians.

    | Workers | Scenario | LaraNet mode | Throughput | P99 | Extra B/req | B/req, LaraNet / Minimal |
    |---:|---|---|---:|---:|---:|---:|

    """);
string[] hosts = ["minimal", "direct", "helper"];
int[] commands = [1, 1, 2, 5];
foreach (var workers in loads)
{
    var runs = new List<JsonElement>();
    for (var index = 0; index < rotationCount; index++)
    {
        // The extra three orders use the original measurements as their first half.
        var reverse = index >= hosts.Length;
        var rotation = index % hosts.Length;
        var suffix = reverse ? "-reverse" : "";
        var path = Path.Combine(output, $"comparison-c{workers}-pool32-r{rotation}{suffix}.txt");
        var reuseOriginal = balance && !reverse;
        if (!summarizeOnly && !reuseOriginal)
            await RunAsync(path, workers, rotation, reverse);

        const string prefix = "COMPARISON_JSON ";
        var json = File.ReadLines(path).Single(line => line.StartsWith(prefix, StringComparison.Ordinal));
        var run = JsonElement.Parse(json.AsSpan(prefix.Length));
        var order = run.GetProperty("order").EnumerateArray().Select(e => e.GetString());
        var expectedOrder = hosts.Skip(rotation).Concat(hosts.Take(rotation));
        if (run.GetProperty("concurrency").GetInt32() != workers ||
            run.GetProperty("dbMaxPoolSize").GetInt32() != 32 ||
            run.GetProperty("warmupSeconds").GetInt32() != 3 ||
            run.GetProperty("durationSeconds").GetInt32() != 8 ||
            run.GetProperty("rotation").GetInt32() != rotation ||
            run.GetProperty("reverseOrder").GetBoolean() != reverse ||
            !order.SequenceEqual(reverse ? expectedOrder.Reverse() : expectedOrder))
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
            report.AppendLine($"| {workers} | {name} | {host} | {throughput} | {p99} | {delta} | {Median(candidate):N0} / {Median(baseline):N0} |");
        }
    }
}

Console.Write(report);
if (!summarizeOnly)
    File.WriteAllText(Path.Combine(output, balance ? $"balanced-c{loads[0]}.md" : "summary.md"), report.ToString());
return 0;

static double Median(double[] values)
{
    var sorted = values.Order().ToArray();
    return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
}

static string Range(IEnumerable<double> observations, string format)
{
    var values = observations.ToArray();
    var low = values.Min().ToString(format);
    var high = values.Max().ToString(format);
    var median = Median(values).ToString(format);
    return low == high ? median : $"{median} ({low} to {high})";
}

static async Task RunAsync(string path, int workers, int rotation, bool reverse)
{
    Console.WriteLine($"Measuring {workers} workers, rotation {rotation}, reverse={reverse}. Writing {path}");
    var connection = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
        ?? "Host=127.0.0.1;Port=5432;Database=laranet_test";
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        ArgumentList =
        {
            "benchmarks/LaraNet.LoadRunner/bin/Release/net10.0/LaraNet.LoadRunner.dll",
            "samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll",
            "benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll",
            workers.ToString(), "3", "8", "--suite", "comparison",
            "--rotation", rotation.ToString(), "--db-max-pool-size", "32", "--connection-string", connection
        }
    };
    if (reverse)
        start.ArgumentList.Add("--reverse-order");
    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start load runner.");
    await process.StandardOutput.BaseStream.CopyToAsync(file);
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"Measurement failed. See {path}.");
}
