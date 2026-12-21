using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using LaraNet.Core.Auth;
using LaraNet.Core.Encryption;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.FinalRound.Benchmarks;

public sealed record M24EchoPayload(int Id, string Title, string Status, long Timestamp);
public sealed record M24BenchUser(int Id, string Name, string Role);
public sealed record M24BenchPost(int Id, int AuthorId, string Title);

[JsonSerializable(typeof(M24EchoPayload))]
public partial class M24JsonContext : JsonSerializerContext;

internal sealed class StaticUserMiddleware(M24BenchUser user) : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        request.SetItem(AuthRequestExtensions.UserItemKey, user);
        return next(request);
    }
}

internal static class M24Server
{
    private static readonly M24EchoPayload FixedPayload = new(42, "LaraNet M24 Benchmark Payload", "published", 1766240000);
    private static readonly M24BenchUser EditorUser = new(7, "Ada", "editor");
    private static readonly M24BenchPost OwnedPost = new(101, 7, "Owned Post");

    public static async Task<int> RunAsync(string[] args)
    {
        var port = int.Parse(args[0], CultureInfo.InvariantCulture);
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        EventHandler exitHandler = (_, _) => { try { cts.Cancel(); } catch (ObjectDisposedException) { } };
        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += exitHandler;

        var staticUserMw = new StaticUserMiddleware(EditorUser);
        var app = Application.Configure()
            .WithServices(s =>
            {
                s.AddGate<M24BenchUser>(gate =>
                {
                    gate.Before((user, _) => user.Role == "superadmin" ? PolicyResult.Allow() : null);
                    gate.Define("edit-article", user => user.Role == "editor");
                    gate.Define<M24BenchPost>("update", (user, post) => post.AuthorId == user.Id);
                });
            })
            .WithMiddleware(m => m.Append(_ => staticUserMw))
            .WithRoutes(r => r.Map(g =>
            {
                g.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("OK")));
                g.Post("/_bench/shutdown", (_, _) =>
                {
                    _ = Task.Run(async () => { await Task.Delay(50); cts.Cancel(); });
                    return ValueTask.FromResult(Response.Text("BYE"));
                });
                g.Get("/_bench/gc", static (_, _) => ValueTask.FromResult(Response.Json(
                    new BenchGcStats(GC.GetTotalAllocatedBytes(precise: true), GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)),
                    M23JsonContext.Default.BenchGcStats)));

                // Echo targets for the HTTP client benchmark
                g.Get("/echo", static (_, _) => ValueTask.FromResult(Response.Json(FixedPayload, M24JsonContext.Default.M24EchoPayload)));
                g.Post("/echo", static async (_, req) =>
                {
                    var body = await req.JsonAsync(M24JsonContext.Default.M24EchoPayload, req.Aborted);
                    return Response.Json(body ?? FixedPayload, M24JsonContext.Default.M24EchoPayload);
                });

                // Gate check routes vs hand-written inline checks
                g.Get("/gate/manual-ability", static (_, req) =>
                {
                    var user = req.GetItem<M24BenchUser>(AuthRequestExtensions.UserItemKey);
                    if (user is null || user.Role != "editor")
                        return ValueTask.FromResult(Response.Text("Forbidden", 403));
                    return ValueTask.FromResult(Response.Text("OK"));
                });
                g.Get("/gate/laranet-ability", static (_, req) =>
                {
                    if (!req.Gate().Allows("edit-article"))
                        return ValueTask.FromResult(Response.Text("Forbidden", 403));
                    return ValueTask.FromResult(Response.Text("OK"));
                });

                g.Get("/gate/manual-resource", static (_, req) =>
                {
                    var user = req.GetItem<M24BenchUser>(AuthRequestExtensions.UserItemKey);
                    if (user is null || OwnedPost.AuthorId != user.Id)
                        return ValueTask.FromResult(Response.Text("Forbidden", 403));
                    return ValueTask.FromResult(Response.Text("OK"));
                });
                g.Get("/gate/laranet-resource", static (_, req) =>
                {
                    if (!req.Gate().Allows("update", OwnedPost))
                        return ValueTask.FromResult(Response.Text("Forbidden", 403));
                    return ValueTask.FromResult(Response.Text("OK"));
                });

                g.Get("/gate/laranet-middleware", static (_, _) => ValueTask.FromResult(Response.Text("OK")))
                    .Can("edit-article");
            }))
            .Build();

        try { await app.RunAsync(port, cts.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= exitHandler;
        }

        await app.DisposeAsync();
        return 0;
    }
}

internal static class M24HttpClientBenchmarkRunner
{
    private static readonly M24EchoPayload OutgoingPayload = new(42, "LaraNet M24 Benchmark Payload", "published", 1766240000);
    private const string BearerToken = "m24-benchmark-bearer-token-0123456789abcdef";

    public static async Task<int> RunAsync(string[] args)
    {
        var baseUrl = args[0];
        var concurrency = int.Parse(args[1], CultureInfo.InvariantCulture);
        var rounds = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 6;

        using var plainHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = Math.Max(64, concurrency * 2),
        };
        using var plainClient = new HttpClient(plainHandler) { Timeout = TimeSpan.FromSeconds(30) };

        using var plainDecompHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = Math.Max(64, concurrency * 2),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        using var plainDecompClient = new HttpClient(plainDecompHandler) { Timeout = TimeSpan.FromSeconds(30) };

        var services = new ServiceCollection();
        services.AddHttp();
        await using var sp = services.BuildServiceProvider();
        var laraFactory = sp.GetRequiredService<HttpFactory>();

        var getUrl = baseUrl + "/echo";
        var postUrl = baseUrl + "/echo";

        // Validate both clients once before timing.
        {
            using var r1 = await plainClient.GetAsync(getUrl);
            r1.EnsureSuccessStatusCode();
            var d1 = JsonSerializer.Deserialize(await r1.Content.ReadAsByteArrayAsync(), M24JsonContext.Default.M24EchoPayload);
            if (d1?.Id != 42) throw new InvalidOperationException("Plain GET failed");

            var r2 = await laraFactory.GetAsync(getUrl);
            if (!r2.Successful() || r2.Json(M24JsonContext.Default.M24EchoPayload)?.Id != 42)
                throw new InvalidOperationException("LaraNet GET failed");

            var r3 = await laraFactory.WithToken(BearerToken).AcceptJson()
                .PostAsync(postUrl, OutgoingPayload, M24JsonContext.Default.M24EchoPayload);
            if (!r3.Successful() || r3.Json(M24JsonContext.Default.M24EchoPayload)?.Id != 42)
                throw new InvalidOperationException("LaraNet POST failed");
        }

        var scenarios = new (string Name, Func<Task> Plain, Func<Task> LaraNet)[]
        {
            (
                "GET JSON (/echo)",
                async () =>
                {
                    using var resp = await plainClient.GetAsync(getUrl, HttpCompletionOption.ResponseContentRead);
                    resp.EnsureSuccessStatusCode();
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    var parsed = JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                },
                async () =>
                {
                    var resp = await laraFactory.GetAsync(getUrl);
                    if (!resp.Successful()) throw new InvalidOperationException();
                    var parsed = resp.Json(M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                }
            ),
            (
                "POST JSON + Bearer (/echo)",
                async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, postUrl);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(OutgoingPayload, M24JsonContext.Default.M24EchoPayload);
                    req.Content = new ByteArrayContent(payloadBytes);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    using var resp = await plainClient.SendAsync(req, HttpCompletionOption.ResponseContentRead);
                    resp.EnsureSuccessStatusCode();
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    var parsed = JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                },
                async () =>
                {
                    var resp = await laraFactory.WithToken(BearerToken).AcceptJson()
                        .PostAsync(postUrl, OutgoingPayload, M24JsonContext.Default.M24EchoPayload);
                    if (!resp.Successful()) throw new InvalidOperationException();
                    var parsed = resp.Json(M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                }
            ),
            (
                "GET JSON vs Plain+Decomp (/echo)",
                async () =>
                {
                    using var resp = await plainDecompClient.GetAsync(getUrl, HttpCompletionOption.ResponseContentRead);
                    resp.EnsureSuccessStatusCode();
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    var parsed = JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                },
                async () =>
                {
                    var resp = await laraFactory.GetAsync(getUrl);
                    if (!resp.Successful()) throw new InvalidOperationException();
                    var parsed = resp.Json(M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                }
            ),
            (
                "POST JSON + Bearer vs Plain+Decomp (/echo)",
                async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, postUrl);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(OutgoingPayload, M24JsonContext.Default.M24EchoPayload);
                    req.Content = new ByteArrayContent(payloadBytes);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    using var resp = await plainDecompClient.SendAsync(req, HttpCompletionOption.ResponseContentRead);
                    resp.EnsureSuccessStatusCode();
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    var parsed = JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                },
                async () =>
                {
                    var resp = await laraFactory.WithToken(BearerToken).AcceptJson()
                        .PostAsync(postUrl, OutgoingPayload, M24JsonContext.Default.M24EchoPayload);
                    if (!resp.Successful()) throw new InvalidOperationException();
                    var parsed = resp.Json(M24JsonContext.Default.M24EchoPayload);
                    if (parsed is null) throw new InvalidOperationException();
                }
            ),
        };

        Console.WriteLine($"# M24 HTTP Client vs Plain HttpClient ({rounds} interleaved pairs, c={concurrency}, warmup=2s, duration=5s)");
        var results = scenarios.ToDictionary(s => s.Name, _ => new List<(PairedHttpRunner.EndpointStats Plain, PairedHttpRunner.EndpointStats Lara)>());

        for (var r = 1; r <= rounds; r++)
        {
            var reversed = r % 2 == 0;
            Console.WriteLine($"\n## Pair {r} ({(reversed ? "reversed: LaraNet -> plain HttpClient" : "forward: plain HttpClient -> LaraNet")})");
            Console.WriteLine("| Scenario | Client | RPS | P50 (ms) | P95 (ms) | P99 (ms) | Client B/req | Gen0 | Errors |");
            Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var sc in scenarios)
            {
                PairedHttpRunner.EndpointStats p, l;
                if (!reversed)
                {
                    p = await MeasureClientAsync(sc.Plain, concurrency, 2, 5);
                    l = await MeasureClientAsync(sc.LaraNet, concurrency, 2, 5);
                }
                else
                {
                    l = await MeasureClientAsync(sc.LaraNet, concurrency, 2, 5);
                    p = await MeasureClientAsync(sc.Plain, concurrency, 2, 5);
                }
                results[sc.Name].Add((p, l));
                Console.WriteLine(FormattableString.Invariant($"| {sc.Name} | plain HttpClient | {p.Rps:F1} | {p.P50Ms:F3} | {p.P95Ms:F3} | {p.P99Ms:F3} | {p.BytesPerReq:F0} | {p.Gen0} | {p.Errors} |"));
                Console.WriteLine(FormattableString.Invariant($"| {sc.Name} | LaraNet Http | {l.Rps:F1} | {l.P50Ms:F3} | {l.P95Ms:F3} | {l.P99Ms:F3} | {l.BytesPerReq:F0} | {l.Gen0} | {l.Errors} |"));
            }
        }

        Console.WriteLine("\n## Median of Paired Ratios");
        Console.WriteLine("| Scenario | Plain RPS | LaraNet RPS | Throughput | Plain P99 (ms) | LaraNet P99 (ms) | P99 Ratio | Plain B/req | LaraNet B/req | Alloc Delta | Errors |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var sc in scenarios)
        {
            var list = results[sc.Name];
            var baseRps = Median(list.Select(x => x.Plain.Rps));
            var candRps = Median(list.Select(x => x.Lara.Rps));
            var rpsRatio = Median(list.Select(x => x.Lara.Rps / x.Plain.Rps * 100.0));
            var baseP99 = Median(list.Select(x => x.Plain.P99Ms));
            var candP99 = Median(list.Select(x => x.Lara.P99Ms));
            var p99Ratio = Median(list.Select(x => x.Lara.P99Ms / x.Plain.P99Ms));
            var baseAlloc = Median(list.Select(x => x.Plain.BytesPerReq));
            var candAlloc = Median(list.Select(x => x.Lara.BytesPerReq));
            var allocDelta = Median(list.Select(x => x.Lara.BytesPerReq - x.Plain.BytesPerReq));
            var errs = list.Sum(x => x.Plain.Errors + x.Lara.Errors);
                Console.WriteLine(FormattableString.Invariant(
                    $"| {sc.Name} | {baseRps:F0} | {candRps:F0} | **{rpsRatio:F1}%** | {baseP99:F3} | {candP99:F3} | **{p99Ratio:F3}×** | {baseAlloc:F0} | {candAlloc:F0} | {allocDelta:+0;-0;0} B | {errs} |"));
        }
        return 0;
    }

    public static async Task<int> RunDiagAsync(string[] args)
    {
        var baseUrl = args[0];
        var getUrl = baseUrl + "/echo";

        using var plainHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), MaxConnectionsPerServer = 64 };
        using var plainClient = new HttpClient(plainHandler) { Timeout = TimeSpan.FromSeconds(30) };

        using var decompHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        using var decompClient = new HttpClient(decompHandler) { Timeout = Timeout.InfiniteTimeSpan };

        var services = new ServiceCollection();
        services.AddHttp();
        await using var sp = services.BuildServiceProvider();
        var laraFactory = sp.GetRequiredService<HttpFactory>();

        var cases = new (string Name, int Conc, Func<Task> Op)[]
        {
            ("Plain GET (c=1)", 1, async () =>
            {
                using var r = await plainClient.GetAsync(getUrl, HttpCompletionOption.ResponseContentRead);
                r.EnsureSuccessStatusCode();
                _ = JsonSerializer.Deserialize(await r.Content.ReadAsByteArrayAsync(), M24JsonContext.Default.M24EchoPayload);
            }),
            ("LaraNet GET (c=1)", 1, async () =>
            {
                var r = await laraFactory.GetAsync(getUrl);
                _ = r.Json(M24JsonContext.Default.M24EchoPayload);
            }),
            ("Plain GET (c=16)", 16, async () =>
            {
                using var r = await plainClient.GetAsync(getUrl, HttpCompletionOption.ResponseContentRead);
                r.EnsureSuccessStatusCode();
                _ = JsonSerializer.Deserialize(await r.Content.ReadAsByteArrayAsync(), M24JsonContext.Default.M24EchoPayload);
            }),
            ("Plain + AutomaticDecompression.All (c=16)", 16, async () =>
            {
                using var r = await decompClient.GetAsync(getUrl, HttpCompletionOption.ResponseContentRead);
                r.EnsureSuccessStatusCode();
                _ = JsonSerializer.Deserialize(await r.Content.ReadAsByteArrayAsync(), M24JsonContext.Default.M24EchoPayload);
            }),
            ("Plain + LinkedCTS.CancelAfter(30s) (c=16)", 16, async () =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                using var r = await plainClient.GetAsync(getUrl, HttpCompletionOption.ResponseContentRead, cts.Token);
                r.EnsureSuccessStatusCode();
                _ = JsonSerializer.Deserialize(await r.Content.ReadAsByteArrayAsync(cts.Token), M24JsonContext.Default.M24EchoPayload);
            }),
            ("Plain + 16KB ReadBodyAsync loop (c=16)", 16, async () =>
            {
                using var r = await plainClient.GetAsync(getUrl, HttpCompletionOption.ResponseHeadersRead);
                r.EnsureSuccessStatusCode();
                await using var stream = await r.Content.ReadAsStreamAsync();
                using var ms = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk)) > 0)
                    ms.Write(chunk, 0, read);
                _ = JsonSerializer.Deserialize(ms.ToArray(), M24JsonContext.Default.M24EchoPayload);
            }),
            ("Plain + LinkedCTS + 16KB ReadBodyAsync (c=16)", 16, async () =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                using var r = await plainClient.GetAsync(getUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                r.EnsureSuccessStatusCode();
                await using var stream = await r.Content.ReadAsStreamAsync(cts.Token);
                using var ms = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, cts.Token)) > 0)
                    ms.Write(chunk, 0, read);
                _ = JsonSerializer.Deserialize(ms.ToArray(), M24JsonContext.Default.M24EchoPayload);
            }),
            ("LaraNet GET Timeout(0) (no CancelAfter) (c=16)", 16, async () =>
            {
                var r = await laraFactory.Timeout(TimeSpan.Zero).GetAsync(getUrl);
                _ = r.Json(M24JsonContext.Default.M24EchoPayload);
            }),
            ("LaraNet GET default (c=16)", 16, async () =>
            {
                var r = await laraFactory.GetAsync(getUrl);
                _ = r.Json(M24JsonContext.Default.M24EchoPayload);
            }),
        };

        Console.WriteLine("# M24 HTTP Client Factor Isolation Diagnostic (warmup=1s, duration=3s)");
        Console.WriteLine("| Case | RPS | P50 (ms) | P99 (ms) | Client B/req | Gen0 |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|");
        foreach (var (name, conc, op) in cases)
        {
            var st = await MeasureClientAsync(op, conc, 1, 3);
            Console.WriteLine(FormattableString.Invariant($"| {name} | {st.Rps:F1} | {st.P50Ms:F3} | {st.P99Ms:F3} | {st.BytesPerReq:F0} | {st.Gen0} |"));
        }
        return 0;
    }

    private static async Task<PairedHttpRunner.EndpointStats> MeasureClientAsync(Func<Task> work, int concurrency, int warmupSec, int durationSec)
    {
        await RunPhaseAsync(work, concurrency, TimeSpan.FromSeconds(warmupSec), record: false);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var gen0Before = GC.CollectionCount(0);
        var sw = Stopwatch.StartNew();
        var (latencies, errors, count) = await RunPhaseAsync(work, concurrency, TimeSpan.FromSeconds(durationSec), record: true);
        sw.Stop();
        var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        var gen0After = GC.CollectionCount(0);

        latencies.Sort();
        var rps = count / sw.Elapsed.TotalSeconds;
        var bytesPerReq = count > 0 ? Math.Max(0, allocAfter - allocBefore) / (double)count : 0;
        return new PairedHttpRunner.EndpointStats(rps, Percentile(latencies, 0.50), Percentile(latencies, 0.95), Percentile(latencies, 0.99), bytesPerReq, Math.Max(0, gen0After - gen0Before), errors, count);
    }

    private static async Task<(List<double> Latencies, int Errors, long Count)> RunPhaseAsync(Func<Task> work, int concurrency, TimeSpan duration, bool record)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        var tasks = new Task<(List<double> Lat, int Err, long Cnt)>[concurrency];
        for (var i = 0; i < concurrency; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                var lat = record ? new List<double>(4096) : new List<double>(0);
                var errs = 0;
                long cnt = 0;
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        await work();
                        cnt++;
                        if (record)
                            lat.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                    }
                    catch
                    {
                        errs++;
                    }
                }
                return (lat, errs, cnt);
            });
        }
        var parts = await Task.WhenAll(tasks);
        var all = new List<double>(parts.Sum(p => p.Lat.Count));
        var errsTotal = 0;
        long cntTotal = 0;
        foreach (var p in parts)
        {
            all.AddRange(p.Lat);
            errsTotal += p.Err;
            cntTotal += p.Cnt;
        }
        return (all, errsTotal, cntTotal);
    }

    private static double Percentile(List<double> sorted, double p)
        => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * p) - 1, 0, sorted.Count - 1)];

    private static double Median(IEnumerable<double> values)
    {
        var s = values.OrderBy(v => v).ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2.0;
    }
}

internal static class M24GateClientRunner
{
    public static Task<int> RunAsync(string[] args)
    {
        var baseUrl = args[0];
        var concurrency = int.Parse(args[1], CultureInfo.InvariantCulture);
        var rounds = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 6;
        var pairs = new PairedHttpRunner.ScenarioPair[]
        {
            new("Gate.Allows(ability)", "/gate/manual-ability", "/gate/laranet-ability"),
            new("Gate.Allows(ability, resource)", "/gate/manual-resource", "/gate/laranet-resource"),
            new("can:edit-article middleware", "/gate/manual-ability", "/gate/laranet-middleware"),
        };
        return PairedHttpRunner.RunPairsAsync($"M24 Gate Check HTTP (c={concurrency})", baseUrl, pairs, concurrency, warmupSec: 2, durationSec: 5, rounds: rounds);
    }
}

public class M24GateAndCryptBenchmarks
{
    private ServiceProvider _sp = null!;
    private Gate _gate = null!;
    private M24BenchUser _user = null!;
    private M24BenchPost _post = null!;
    private Encrypter _cbc256 = null!;
    private Encrypter _gcm256 = null!;
    private byte[] _key32 = null!;
    private string _plain = null!;
    private string _cbcCipher = null!;
    private string _gcmCipher = null!;

    [GlobalSetup]
    public void Setup()
    {
        var services = new ServiceCollection();
        services.AddGate<M24BenchUser>(gate =>
        {
            gate.Before((user, _) => user.Role == "superadmin" ? PolicyResult.Allow() : null);
            gate.Define("edit-article", user => user.Role == "editor");
            gate.Define<M24BenchPost>("update", (user, post) => post.AuthorId == user.Id);
        });
        _sp = services.BuildServiceProvider();
        _gate = _sp.GetRequiredService<Gate>();
        _user = new M24BenchUser(7, "Ada", "editor");
        _post = new M24BenchPost(101, 7, "Owned Post");

        _key32 = RandomNumberGenerator.GetBytes(32);
        _cbc256 = new Encrypter(_key32, "aes-256-cbc");
        _gcm256 = new Encrypter(_key32, "aes-256-gcm");
        _plain = "session-payload:user_id=42&role=editor&csrf=9f86d081884c7d659a2feaa0c55ad015";
        _cbcCipher = _cbc256.EncryptString(_plain);
        _gcmCipher = _gcm256.EncryptString(_plain);
    }

    [GlobalCleanup]
    public void Cleanup() => _sp.Dispose();

    [Benchmark(Baseline = true)]
    public bool HandWritten_Ability() => _user.Role == "editor";

    [Benchmark]
    public bool Gate_Inspect_Ability() => _gate.Inspect(_sp, _user, "edit-article").IsAllowed;

    [Benchmark]
    public bool Gate_Inspect_Resource() => _gate.Inspect(_sp, _user, "update", _post).IsAllowed;

    [Benchmark]
    public string Crypt_Encrypt_Aes256Cbc() => _cbc256.EncryptString(_plain);

    [Benchmark]
    public string Crypt_Decrypt_Aes256Cbc() => _cbc256.DecryptString(_cbcCipher);

    [Benchmark]
    public string Crypt_Encrypt_Aes256Gcm() => _gcm256.EncryptString(_plain);

    [Benchmark]
    public string Crypt_Decrypt_Aes256Gcm() => _gcm256.DecryptString(_gcmCipher);

    [Benchmark]
    public byte[] Raw_AesGcm_Encrypt()
    {
        var plainBytes = Encoding.UTF8.GetBytes(_plain);
        var nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key32, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);
        return cipher;
    }
}

public class M24HttpClientBenchmarks
{
    private static readonly M24EchoPayload FixedPayload = new(42, "LaraNet M24 Benchmark Payload", "published", 1766240000);
    private const string BearerToken = "m24-benchmark-bearer-token-0123456789abcdef";

    private Application _app = null!;
    private CancellationTokenSource _serverCts = null!;
    private Task _serverTask = null!;
    private ServiceProvider _sp = null!;
    private HttpFactory _laraFactory = null!;
    private SocketsHttpHandler _plainHandler = null!;
    private HttpClient _plainClient = null!;
    private SocketsHttpHandler _decompHandler = null!;
    private HttpClient _decompClient = null!;
    private string _echoUrl = null!;

    [GlobalSetup]
    public void Setup()
    {
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        _serverCts = new CancellationTokenSource();
        _app = Application.Configure()
            .WithRoutes(r => r.Map(g =>
            {
                g.Get("/health", static (_, _) => ValueTask.FromResult(Response.Text("OK")));
                g.Get("/echo", static (_, _) => ValueTask.FromResult(Response.Json(FixedPayload, M24JsonContext.Default.M24EchoPayload)));
                g.Post("/echo", static async (_, req) =>
                {
                    var body = await req.JsonAsync(M24JsonContext.Default.M24EchoPayload, req.Aborted);
                    return Response.Json(body ?? FixedPayload, M24JsonContext.Default.M24EchoPayload);
                });
            }))
            .Build();
        _serverTask = _app.RunAsync(port, _serverCts.Token);
        _echoUrl = $"http://127.0.0.1:{port}/echo";

        _plainHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2), MaxConnectionsPerServer = 64 };
        _plainClient = new HttpClient(_plainHandler) { Timeout = TimeSpan.FromSeconds(30) };

        _decompHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };
        _decompClient = new HttpClient(_decompHandler) { Timeout = TimeSpan.FromSeconds(30) };

        var services = new ServiceCollection();
        services.AddHttp();
        _sp = services.BuildServiceProvider();
        _laraFactory = _sp.GetRequiredService<HttpFactory>();

        // Wait for server readiness and warm up pools.
        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var health = _plainClient.GetAsync($"http://127.0.0.1:{port}/health").GetAwaiter().GetResult();
                if (health.IsSuccessStatusCode)
                    break;
            }
            catch
            {
                Thread.Sleep(25);
            }
        }
        _ = Plain_Get_Json().GetAwaiter().GetResult();
        _ = Plain_Decomp_Get_Json().GetAwaiter().GetResult();
        _ = LaraNet_Get_Json().GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _plainClient.Dispose();
        _plainHandler.Dispose();
        _decompClient.Dispose();
        _decompHandler.Dispose();
        _sp.Dispose();
        _serverCts.Cancel();
        try { _serverTask.GetAwaiter().GetResult(); } catch { }
        _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _serverCts.Dispose();
    }

    [Benchmark(Baseline = true)]
    public async Task<int> Plain_Get_Json()
    {
        using var resp = await _plainClient.GetAsync(_echoUrl, HttpCompletionOption.ResponseContentRead);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        return JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload)!.Id;
    }

    [Benchmark]
    public async Task<int> Plain_Decomp_Get_Json()
    {
        using var resp = await _decompClient.GetAsync(_echoUrl, HttpCompletionOption.ResponseContentRead);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        return JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload)!.Id;
    }

    [Benchmark]
    public async Task<int> LaraNet_Get_Json()
    {
        var resp = await _laraFactory.GetAsync(_echoUrl);
        return resp.Json(M24JsonContext.Default.M24EchoPayload)!.Id;
    }

    [Benchmark]
    public async Task<int> Plain_Post_Bearer_Json()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _echoUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(FixedPayload, M24JsonContext.Default.M24EchoPayload));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await _plainClient.SendAsync(req, HttpCompletionOption.ResponseContentRead);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        return JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload)!.Id;
    }

    [Benchmark]
    public async Task<int> Plain_Decomp_Post_Bearer_Json()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, _echoUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BearerToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(FixedPayload, M24JsonContext.Default.M24EchoPayload));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await _decompClient.SendAsync(req, HttpCompletionOption.ResponseContentRead);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        return JsonSerializer.Deserialize(bytes, M24JsonContext.Default.M24EchoPayload)!.Id;
    }

    [Benchmark]
    public async Task<int> LaraNet_Post_Bearer_Json()
    {
        var resp = await _laraFactory.WithToken(BearerToken).AcceptJson()
            .PostAsync(_echoUrl, FixedPayload, M24JsonContext.Default.M24EchoPayload);
        return resp.Json(M24JsonContext.Default.M24EchoPayload)!.Id;
    }
}
