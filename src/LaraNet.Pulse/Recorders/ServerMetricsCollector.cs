using System.Globalization;
using System.Text.Json.Nodes;
using LaraNet.Core.Events;

namespace LaraNet.Pulse.Recorders;

public sealed record StorageMountSnapshot(string Directory, long TotalMb, long UsedMb);

public sealed record ServerMetricsSnapshot(
    string Name,
    int CpuPercent,
    long MemoryUsedMb,
    long MemoryTotalMb,
    IReadOnlyList<StorageMountSnapshot> Storage);

/// <summary>
/// Collects host CPU, memory, and disk usage for the <see cref="ServersRecorder"/>.
/// Reads Linux <c>/proc/stat</c>, <c>/proc/meminfo</c>, and <see cref="DriveInfo"/>; falls back gracefully on non-Linux hosts.
/// </summary>
public sealed class ServerMetricsCollector
{
    private (long Idle, long Total)? _lastCpuSample;

    public ServerMetricsSnapshot Collect(string serverName, IReadOnlyList<string> directories)
    {
        var cpu = ReadCpuPercent();
        var (memUsedMb, memTotalMb) = ReadMemoryMb();
        var mounts = ReadStorageMb(directories);
        return new ServerMetricsSnapshot(serverName, cpu, memUsedMb, memTotalMb, mounts);
    }

    private int ReadCpuPercent()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/stat"))
        {
            try
            {
                var sample = ParseProcStat();
                if (sample is not null)
                {
                    if (_lastCpuSample is { } prev)
                    {
                        var totalDelta = sample.Value.Total - prev.Total;
                        var idleDelta = sample.Value.Idle - prev.Idle;
                        _lastCpuSample = sample;
                        if (totalDelta > 0)
                        {
                            var busy = Math.Clamp((int)Math.Round(100.0 * (totalDelta - idleDelta) / totalDelta), 0, 100);
                            return busy;
                        }
                    }
                    else
                    {
                        _lastCpuSample = sample;
                    }
                }
            }
            catch
            {
                // Fall through to 0%.
            }
        }
        return 0;
    }

    private static (long Idle, long Total)? ParseProcStat()
    {
        using var reader = new StreamReader("/proc/stat");
        var line = reader.ReadLine();
        if (line is null || !line.StartsWith("cpu ", StringComparison.Ordinal))
            return null;

        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5)
            return null;

        long total = 0;
        long idle = 0;
        for (var i = 1; i < parts.Length; i++)
        {
            if (long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
            {
                total += val;
                if (i is 4 or 5) // idle + iowait
                    idle += val;
            }
        }
        return (idle, total);
    }

    private static (long UsedMb, long TotalMb) ReadMemoryMb()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
        {
            try
            {
                long totalKb = 0;
                long availKb = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                        totalKb = ParseMemInfoKb(line);
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        availKb = ParseMemInfoKb(line);

                    if (totalKb > 0 && availKb > 0)
                        break;
                }

                if (totalKb > 0)
                {
                    var totalMb = totalKb / 1024;
                    var usedMb = Math.Max(0, (totalKb - availKb) / 1024);
                    return (usedMb, totalMb);
                }
            }
            catch
            {
                // Fall through to GC info.
            }
        }

        var gcInfo = GC.GetGCMemoryInfo();
        var fallbackTotalMb = Math.Max(1, gcInfo.TotalAvailableMemoryBytes / (1024 * 1024));
        var fallbackUsedMb = Math.Max(0, Environment.WorkingSet / (1024 * 1024));
        return (fallbackUsedMb, fallbackTotalMb);
    }

    private static long ParseMemInfoKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)
            ? kb
            : 0;
    }

    private static List<StorageMountSnapshot> ReadStorageMb(IReadOnlyList<string> directories)
    {
        var list = new List<StorageMountSnapshot>();
        var dirs = directories.Count == 0 ? ["/"] : directories;
        foreach (var dir in dirs)
        {
            try
            {
                var drive = new DriveInfo(dir);
                if (!drive.IsReady)
                    continue;
                var totalMb = drive.TotalSize / (1024 * 1024);
                var usedMb = Math.Max(0, (drive.TotalSize - drive.AvailableFreeSpace) / (1024 * 1024));
                list.Add(new StorageMountSnapshot(dir, totalMb, usedMb));
            }
            catch
            {
                // Ignore inaccessible mount points.
            }
        }
        return list;
    }
}

/// <summary>Recorder #1: <c>Servers</c> — records CPU, memory, and disk usage on <see cref="PulseSharedBeat"/>.</summary>
public sealed class ServersRecorder(ServerMetricsCollector collector) : IPulseRecorder
{
    private IDisposable? _subscription;
    private volatile bool _disposed;

    public void Register(Pulse pulse, EventDispatcher events)
    {
        _subscription = events.Subscribe<PulseSharedBeat>(beat =>
        {
            var opts = pulse.Options.Recorders.Servers;
            if (_disposed || !opts.Enabled || !pulse.IsRecording)
                return;

            var snap = collector.Collect(opts.ServerName, opts.Directories);
            var slug = Slugify(snap.Name);

            pulse.Record("cpu", slug, snap.CpuPercent, beat.Timestamp, PulseAggregate.Avg, onlyBuckets: true);
            pulse.Record("memory", slug, snap.MemoryUsedMb, beat.Timestamp, PulseAggregate.Avg, onlyBuckets: true);

            var storageArr = new JsonArray();
            foreach (var m in snap.Storage)
            {
                storageArr.Add((JsonNode)new JsonObject
                {
                    ["directory"] = m.Directory,
                    ["total"] = m.TotalMb,
                    ["used"] = m.UsedMb,
                });
            }

            var systemJson = new JsonObject
            {
                ["name"] = snap.Name,
                ["cpu"] = snap.CpuPercent,
                ["memory_used"] = snap.MemoryUsedMb,
                ["memory_total"] = snap.MemoryTotalMb,
                ["storage"] = storageArr,
            };

            pulse.Set("system", slug, systemJson.ToJsonString(), beat.Timestamp);
        });
    }

    private static string Slugify(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "default";
        Span<char> buf = stackalloc char[Math.Min(name.Length, 128)];
        var len = 0;
        foreach (var ch in name)
        {
            if (len >= buf.Length) break;
            buf[len++] = char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-';
        }
        return new string(buf[..len]).Trim('-');
    }

    public void Dispose()
    {
        _disposed = true;
        _subscription?.Dispose();
        _subscription = null;
    }
}
