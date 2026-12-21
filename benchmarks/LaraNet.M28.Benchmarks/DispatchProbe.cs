using System.Diagnostics;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Pulse;
using LaraNet.Pulse.Ingest;
using LaraNet.Telescope;
using LaraNet.Telescope.Recording;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// Isolate synchronous producer work. No hosted services, storage, Kestrel or load client.
// The small queues fill during warmup. The large ones must fit the entire sample.
internal static class DispatchProbe
{
    private const int Warmup = 2_048;
    private const int Count = 4_096;

    public static void Run()
    {
        Console.WriteLine($"gcServer={System.Runtime.GCSettings.IsServerGC} dispatch={Warmup}/{Count} health-kernel=65536/262144 (warmup/measured)");
        Console.WriteLine("round|route|mode|ns/op|p99 ns|B/op|drops");
        string[] modes = ["pulse-default", "pulse-all", "telescope-full", "telescope-open", "telescope-all-full", "telescope-all-open"];
        for (var round = 1; round <= 5; round++)
        {
            string[] controls = ["off", "disabled", "empty-listener", "default"];
            foreach (var mode in round % 2 == 1 ? controls.AsEnumerable() : controls.Reverse())
                Health(round, mode);
            foreach (var route in new[] { "get", "post", "posts" })
                foreach (var mode in round % 2 == 1 ? modes.AsEnumerable() : modes.Reverse())
                    Measure(round, route, mode);
        }
    }

    // Same cached response as HttpKernelBenchmarks.Scenario1_Health_KernelOnly.
    private static void Health(int round, string mode)
    {
        var services = new ServiceCollection();
        if (mode != "off")
            services.AddPulse(options =>
            {
                options.Enabled = mode == "default";
                options.ConnectionFactory = _ => throw new InvalidOperationException();
            });
        using var provider = services.BuildServiceProvider();
        if (mode != "off") provider.GetRequiredService<LaraNet.Pulse.Pulse>();
        if (mode == "empty-listener")
            provider.GetRequiredService<EventDispatcher>().Listen<RequestHandled>(static _ => { });

        var ok = Response.Text("OK").Freeze();
        var router = new RadixRouter();
        router.Get("/health", (_, _) => ValueTask.FromResult(ok));
        var kernel = new HttpKernel(provider, router);
        var request = Request.Create("GET", "/health");
        void Invoke()
        {
            if (kernel.HandleAsync(request, default).GetAwaiter().GetResult() != ok)
                throw new InvalidOperationException("Unexpected health response.");
        }
        Sample(round, "health-kernel", mode, Invoke, static () => 0, false, 65_536, 262_144);
        if (mode == "empty-listener")
        {
            var events = provider.GetRequiredService<EventDispatcher>();
            var handled = new RequestHandled(request, ok, TimeSpan.Zero, "/health", null);
            Sample(round, "dispatch", "reuse-event", () => events.Dispatch(handled),
                static () => 0, false, Warmup, Count);
        }
    }

    private static void Measure(int round, string route, string mode)
    {
        var pulse = mode.StartsWith("pulse", StringComparison.Ordinal);
        var all = mode.Contains("-all", StringComparison.Ordinal);
        var full = mode.EndsWith("-full", StringComparison.Ordinal);
        var services = new ServiceCollection();
        if (pulse)
            services.AddPulse(options =>
            {
                options.Enabled = true;
                options.ConnectionFactory = _ => throw new InvalidOperationException();
                options.IngestBuffer = (Warmup + Count) * 4;
                options.Recorders.SlowRequests.Ignore.Add("^/_bench($|/)");
                options.Recorders.SlowRequests.Ignore.Add("^/_diagnostics($|/)");
                if (all)
                    options.Recorders.SlowRequests.ThresholdMs = options.Recorders.SlowQueries.ThresholdMs = 0;
            });
        else
            services.AddTelescope(options =>
            {
                options.Enabled = true;
                options.ConnectionFactory = _ => throw new InvalidOperationException();
                options.BufferCapacity = full ? 1 : (Warmup + Count) * 8;
                options.IgnorePaths.Add("_bench*");
                options.IgnorePaths.Add("_diagnostics*");
                options.IgnoreFrameworkEvents = !all;
                if (all) options.Watchers.Query.SlowMs = 0;
            });

        using var provider = services.BuildServiceProvider();
        if (pulse) provider.GetRequiredService<LaraNet.Pulse.Pulse>();
        else provider.GetRequiredService<LaraNet.Telescope.Telescope>();
        var events = provider.GetRequiredService<EventDispatcher>();
        long Drops() => pulse ? provider.GetRequiredService<PulseBuffer>().DroppedItems
            : provider.GetRequiredService<TelescopeBuffer>().DroppedEntries;

        var raw = new DefaultHttpContext().Request;
        raw.Method = route == "post" ? "POST" : "GET";
        raw.Path = route switch { "posts" => "/api/v1/posts", "post" => "/api/v1/users", _ => "/api/v1/users/42" };
        raw.Host = new HostString("localhost");
        if (route == "post")
        {
            raw.ContentType = "application/json";
            raw.Body = new MemoryStream("""{"name":"Bench User","email":"bench@example.com","role":"editor"}"""u8.ToArray());
            raw.ContentLength = raw.Body.Length;
        }
        if (route == "posts") raw.QueryString = new QueryString("?page=1&pageSize=20");
        var request = new Request(raw);
        var response = Response.Text("ok", route == "post" ? 201 : 200);
        var elapsed = TimeSpan.FromMilliseconds(1);
        void Dispatch()
        {
            if (!pulse) events.Dispatch(new RequestStarting(request));
            if (route == "posts")
            {
                events.Dispatch(new QueryExecuted("pgsql", "SELECT count(*) FROM posts", [], elapsed));
                QueryParameter[] parameters = pulse ? [] : [new("size", 20, "Int32"), new("offset", 0, "Int32")];
                events.Dispatch(new QueryExecuted("pgsql", "SELECT id, title FROM posts LIMIT @size OFFSET @offset", parameters, elapsed));
            }
            events.Dispatch(new RequestHandled(request, response, elapsed, request.Path, null));
        }

        Sample(round, route, mode, Dispatch, Drops, full, Warmup, Count);
    }

    private static void Sample(int round, string route, string mode, Action dispatch,
        Func<long> dropped, bool full, int warmup, int count)
    {
        for (var i = 0; i < warmup; i++) dispatch();
        var drops = dropped();
        var ticks = new long[count];
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var before = Stopwatch.GetTimestamp();
            dispatch();
            ticks[i] = Stopwatch.GetTimestamp() - before;
        }
        var ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        drops = dropped() - drops;
        if (full ? drops < count : drops != 0) throw new InvalidOperationException("Unexpected buffer state.");
        Array.Sort(ticks);
        var p99 = ticks[(int)(count * 0.99)] * 1e9 / Stopwatch.Frequency;
        Console.WriteLine($"{round}|{route}|{mode}|{ns / count:F1}|{p99:F1}|{(double)bytes / count:F1}|{drops}");
    }
}
