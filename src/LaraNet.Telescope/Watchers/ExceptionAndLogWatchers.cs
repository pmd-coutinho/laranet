using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Events;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Logging;

namespace LaraNet.Telescope.Watchers;

/// <summary>
/// Watches reported exceptions via <see cref="ExceptionReported"/>, grouping occurrences by <c>family_hash</c>.
/// </summary>
public sealed class ExceptionWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Exception)
            return;

        events.Listen<ExceptionReported>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var ex = e.Exception;
            var trace = new StackTrace(ex, fNeedFileInfo: true);
            var frames = new JsonArray();
            string file = string.Empty;
            int line = 0;

            foreach (var frame in trace.GetFrames())
            {
                var frameFile = frame.GetFileName() ?? string.Empty;
                var frameLine = frame.GetFileLineNumber();
                var methodInfo = DiagnosticMethodInfo.Create(frame);
                var methodName = methodInfo is null ? string.Empty : $"{methodInfo.DeclaringTypeName}.{methodInfo.Name}";

                if (string.IsNullOrEmpty(file) && !string.IsNullOrEmpty(frameFile))
                {
                    file = frameFile;
                    line = frameLine;
                }

                frames.Add((JsonNode)new JsonObject
                {
                    ["file"] = frameFile,
                    ["line"] = frameLine,
                    ["call"] = methodName,
                });
            }

            var className = ex.GetType().FullName ?? ex.GetType().Name;
            var hashInput = $"{file}:{line}:{className}:{ex.Message}:{DateTimeOffset.UtcNow:yyyy-MM-dd}";
            var familyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)))[..16];

            var ctxObj = new JsonObject();
            if (e.Context is not null)
            {
                foreach (var (k, v) in e.Context)
                    ctxObj[k] = v?.ToString();
            }

            var content = new JsonObject
            {
                ["class"] = className,
                ["file"] = file,
                ["line"] = line,
                ["message"] = ex.Message,
                ["context"] = ctxObj,
                ["trace"] = frames,
                ["line_preview"] = ReadLinePreview(file, line),
                ["occurrences"] = 1,
                ["hostname"] = Environment.MachineName,
            };

            var entry = IncomingEntry.Make(EntryType.Exception, content)
                .WithFamilyHash(familyHash)
                .WithTag(className);

            telescope.Record(entry);
        });
    }

    private static JsonObject ReadLinePreview(string file, int line)
    {
        var preview = new JsonObject();
        if (string.IsNullOrEmpty(file) || line <= 0 || !File.Exists(file))
            return preview;

        try
        {
            var lines = File.ReadAllLines(file);
            var start = Math.Max(1, line - 8);
            var end = Math.Min(lines.Length, line + 8);
            for (var i = start; i <= end; i++)
                preview[i.ToString()] = lines[i - 1];
        }
        catch
        {
            // File may not be readable in production/AOT.
        }
        return preview;
    }

    public void Dispose() { }
}

/// <summary>
/// Watches log entries via <see cref="MessageLogged"/>, respecting <see cref="LogWatcherOptions.Level"/>.
/// </summary>
public sealed class LogWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events)
    {
        if (!telescope.Options.Watchers.Log.Enabled)
            return;

        events.Listen<MessageLogged>(e =>
        {
            if (!telescope.IsRecording)
                return;

            var minLevel = telescope.Options.Watchers.Log.Level;
            if (e.Level < minLevel)
                return;

            var ctx = new JsonObject();
            foreach (var (k, v) in e.Context)
            {
                if (telescope.Options.HiddenRequestParameters.Contains(k))
                    ctx[k] = Recording.TelescopeScrubber.Mask;
                else
                    ctx[k] = v?.ToString();
            }
            if (e.Extra.Count > 0)
            {
                var extra = new JsonObject();
                foreach (var (k, v) in e.Extra)
                    extra[k] = v?.ToString();
                ctx["_extra"] = extra;
            }

            var content = new JsonObject
            {
                ["level"] = e.Level.ToString().ToLowerInvariant(),
                ["message"] = e.Message,
                ["context"] = ctx,
                ["channel"] = e.Channel,
                ["hostname"] = Environment.MachineName,
            };

            telescope.Record(IncomingEntry.Make(EntryType.Log, content));
        });
    }

    public void Dispose() { }
}

/// <summary>
/// Marker watcher for <see cref="Telescope.Dump"/> (Laravel's <c>DumpWatcher</c> adapted for .NET where no PHP VarDumper exists).
/// </summary>
public sealed class DumpWatcher : ITelescopeWatcher
{
    public void Register(Telescope telescope, EventDispatcher events) { }
    public void Dispose() { }
}
