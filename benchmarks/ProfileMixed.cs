#:property PublishAot=false
#:project ../samples/Publishing/Publishing.Data/Publishing.Data.csproj
// Run from the repository root with dotnet run --file benchmarks/ProfileMixed.cs -c Release.
// Process-wide allocation deltas on one route at a time, with worker and diagnostics polling off.
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Publishing.Data;

var connection = Environment.GetEnvironmentVariable("LARANET_TEST_CONNECTION_STRING")
    ?? "Host=127.0.0.1;Database=laranet_test";
var key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
var token = new AuthorTokenAuthenticator(key).CreateToken(PostDatabaseInitializer.DefaultAuthorId);
const int warmup = 1000, measured = 3000;
Console.WriteLine($"Warmup {warmup}, measured {measured} sequential requests per route, bytes/request.");
foreach (var mode in new[] { "raw", "minimal", "adapter", "adapter", "minimal", "raw" })
{
    await using var schema = await PostTestSchema.CreateAsync(connection);
    await PostDatabaseInitializer.MigrateAndSeedAsync(schema.ConnectionString);
    await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(schema.ConnectionString, warmup + measured, "probe");
    var dll = mode == "minimal" ? "benchmarks/MinimalApi.Baseline/bin/Release/net10.0/MinimalApi.Baseline.dll"
        : "samples/Publishing/Publishing.App/bin/Release/net10.0/Publishing.App.dll";
    var host = new ProcessStartInfo("dotnet")
    {
        ArgumentList = { dll, "--port", "18084" },
        UseShellExecute = false, RedirectStandardOutput = true
    };
    if (mode == "adapter") host.ArgumentList.Add("--aspnet-host");
    host.Environment["LARANET_CONNECTION_STRING"] = schema.ConnectionString;
    host.Environment["LARANET_AUTH_SIGNING_KEY"] = key;
    host.Environment["LARANET_DATA_MODE"] = "direct";
    host.Environment.Remove("LARANET_ENABLE_WORKER");
    using var server = Process.Start(host)!;
    using var client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18084") };
    try
    {
        for (var i = 0; ; i++)
        {
            try
            {
                if ((await client.GetFromJsonAsync<DbDiagnosticsSnapshot>("/_diagnostics/db"))?.ProcessId != server.Id)
                    throw new InvalidOperationException("Unexpected listener.");
                break;
            }
            catch (HttpRequestException) when (i < 100 && !server.HasExited) { await Task.Delay(100); }
        }
        foreach (var route in new[] { "health", "invalid", "read", "miss", "create", "edit", "publish" })
        {
            long before = 0;
            for (int i = 1; i <= warmup + measured; i++)
            {
                if (i == warmup + 1) before = await Bytes();
                const string posts = "/api/v1/posts";
                using var req = route switch
                {
                    "health" => new HttpRequestMessage(HttpMethod.Get, "/health"),
                    "invalid" => new HttpRequestMessage(HttpMethod.Post, posts)
                        { Content = JsonContent.Create(new { slug = "bad", title = "", body = "" }) },
                    "read" => new HttpRequestMessage(HttpMethod.Get, posts + "/hello-laranet"),
                    "miss" => new HttpRequestMessage(HttpMethod.Get, posts + "/absent-m7"),
                    "create" => new HttpRequestMessage(HttpMethod.Post, posts)
                        { Content = JsonContent.Create(new { slug = $"mix-{i}", title = "Draft", body = "Original" }) },
                    "edit" => new HttpRequestMessage(HttpMethod.Put, posts + $"/mix-{i}")
                        { Content = JsonContent.Create(new { title = "Edited", body = "Final" }) },
                    _ => new HttpRequestMessage(HttpMethod.Post, posts + $"/probe-{i:D6}/publish")
                };
                if (route == "edit") req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(req);
                if ((int)response.StatusCode != (route switch { "invalid" => 422, "miss" => 404, "create" => 201, _ => 200 }))
                    throw new InvalidOperationException($"{mode} {route}: {response.StatusCode}");
            }
            Console.WriteLine($"{mode} {route} {(await Bytes() - before) / (double)measured:F1}");
        }
        async Task<long> Bytes() =>
            (await client.GetFromJsonAsync<JsonElement>("/_diagnostics/gc")).GetProperty("totalAllocatedBytes").GetInt64();
    }
    finally
    {
        if (!server.HasExited) server.Kill();
        await server.WaitForExitAsync();
    }
}
