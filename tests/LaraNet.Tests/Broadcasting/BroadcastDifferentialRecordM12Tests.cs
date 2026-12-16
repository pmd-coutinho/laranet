using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// <c>conformance/broadcast/compare.mjs</c> in C#, so the suite can check the committed recordings without Node. Same
/// rules, same <c>diff.txt</c> text: every differing line must be listed in <c>expected-differences.json</c>, and the
/// only reordering accepted is two adjacent lines of different sockets swapping places (D2).
/// <see cref="BroadcastDifferentialRecordM12Tests.Compare_mjs_and_the_csharp_port_agree_on_the_recordings"/> keeps the two in step.
/// </summary>
public static class BroadcastDifferential
{
    public sealed record Result(string DiffText, IReadOnlyList<string> Undocumented, int Documented);

    public static Result Compare(JsonObject reverb, JsonObject laranet, JsonObject expected)
    {
        var report = new List<string>();
        var undocumented = new List<string>();
        var documented = 0;
        var lines = 0;
        foreach (var (scenario, node) in reverb)
        {
            var r = Lines(node);
            var l = Lines(laranet[scenario]);
            var allowed = expected[scenario] is JsonArray entries ? entries.Select(static e => e!.AsObject()).ToList() : [];
            lines += r.Count;
            for (var i = 0; i < Math.Max(r.Count, l.Count); i++)
            {
                var ri = At(r, i);
                var li = At(l, i);
                if (ri == li)
                    continue;
                var next = At(r, i + 1);
                if (ri is not null && ri == At(l, i + 1) && next == li && Who(ri) != Who(next))
                {
                    report.Add($"{scenario}[{i}..{i + 1}] reordered across sockets (D2): {Who(ri)} / {Who(next)}");
                    i++;
                    continue;
                }
                var match = allowed.FirstOrDefault(d => (string?)d["reverb"] == ri && (string?)d["laranet"] == li);
                report.Add($"{scenario}[{i}]\n  reverb:  {ri ?? "(none)"}\n  laranet: {li ?? "(none)"}\n  " +
                           (match is null ? "UNDOCUMENTED" : "documented: " + (string?)match["why"]));
                if (match is null)
                    undocumented.Add($"{scenario}[{i}]");
                else
                    documented++;
            }
        }
        var verdict = undocumented.Count > 0 ? $"FAIL (undocumented: {string.Join(", ", undocumented)})" : "PASS";
        var summary = $"{verdict}: {reverb.Count} scenarios, {lines} Reverb lines, {documented} documented differences, {undocumented.Count} undocumented";
        return new Result(string.Join("\n", report) + $"\n\n{summary}\n", undocumented, documented);
    }

    private static List<string> Lines(JsonNode? node) => node is JsonArray array ? array.Select(static n => (string)n!).ToList() : [];

    private static string? At(List<string> lines, int i) => i < lines.Count ? lines[i] : null;

    // JavaScript's line?.split(' ', 1)[0]: the socket name in front of each transcript line.
    private static string? Who(string? line) => line?.Split(' ', 2)[0];
}

/// <summary>
/// The committed result of the Reverb differential (<c>conformance/broadcast/recorded/</c>) must be a passing one.
/// R1 re-recorded the transcripts, <c>run.sh</c> exited 1 with two undocumented differences, and the failing
/// <c>diff.txt</c> was committed anyway: nothing in the suite or CI read it. These tests fail on such a commit.
/// </summary>
public sealed class BroadcastDifferentialRecordM12Tests
{
    private static string Recorded => Path.Combine(Conformance, "recorded");

    private static string Conformance
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
                directory = directory.Parent;
            Assert.NotNull(directory);
            return Path.Combine(directory!.FullName, "conformance", "broadcast");
        }
    }

    private static JsonObject Load(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static BroadcastDifferential.Result CompareRecordings() => BroadcastDifferential.Compare(
        Load(Path.Combine(Recorded, "reverb.json")),
        Load(Path.Combine(Recorded, "laranet.json")),
        Load(Path.Combine(Conformance, "expected-differences.json")));

    /// <summary>Needs no Node, so it never skips: the transcripts differ only where documented, and the committed
    /// diff.txt is exactly what the comparison writes (neither failing nor stale).</summary>
    [Fact]
    public void The_recorded_transcripts_pass_and_the_recorded_diff_is_current()
    {
        var result = CompareRecordings();
        Assert.True(result.Undocumented.Count == 0, "Undocumented differences: " + string.Join(", ", result.Undocumented));
        Assert.Equal(result.DiffText, File.ReadAllText(Path.Combine(Recorded, "diff.txt")).ReplaceLineEndings("\n"));
        Assert.StartsWith("PASS: ", result.DiffText.TrimEnd().Split('\n')[^1]);
    }

    /// <summary>compare.mjs (what run.sh uses) and the C# port give the same verdict and the same diff.txt.</summary>
    [InertiaPageGeneratorM11Tests.NodeFact]
    public async Task Compare_mjs_and_the_csharp_port_agree_on_the_recordings()
    {
        var scratch = Directory.CreateTempSubdirectory("laranet-differential-");
        try
        {
            var laranet = Path.Combine(scratch.FullName, "laranet.json");
            File.Copy(Path.Combine(Recorded, "laranet.json"), laranet);
            using var node = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("LARANET_NODE") ?? "node")
            {
                ArgumentList =
                {
                    Path.Combine(Conformance, "compare.mjs"),
                    Path.Combine(Recorded, "reverb.json"),
                    laranet,
                    Path.Combine(Conformance, "expected-differences.json"),
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var stdout = node.StandardOutput.ReadToEndAsync();
            var stderr = node.StandardError.ReadToEndAsync();
            await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var expected = CompareRecordings();
            Assert.True(node.ExitCode == (expected.Undocumented.Count > 0 ? 1 : 0),
                $"compare.mjs exited {node.ExitCode}:\n{await stdout}\n{await stderr}");
            Assert.Equal(expected.DiffText, File.ReadAllText(Path.Combine(scratch.FullName, "diff.txt")).ReplaceLineEndings("\n"));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
