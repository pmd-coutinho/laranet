using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Encryption;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http.Client;
using LaraNet.Core.Pagination;
using LaraNet.Generated;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// M24 under Native AOT: the HTTP client talks to a local Kestrel server (JSON both ways through source-generated
// contexts, form bodies, headers and a token, a redirect, a retry, a timeout and a pool); Crypt decrypts payloads
// Laravel 12 made (CBC and GCM, a previous key, a serialized array) and its own; the gate answers with a before hook,
// a defined ability and a policy; an authorization denial is not reported by the exception handler. Since the review:
// a self-signed TLS endpoint (refused, then accepted WithoutVerifying), DenyPrivateNetworks refusing loopback, a gzip
// body over the size limit, a LaraNet.Testing fake, and the exception handler's JSON and debug page through the kernel.
// Exits 0 only when all of it holds.
var failures = new List<string>();
void Check(bool condition, string what)
{
    if (!condition)
        failures.Add(what);
}

// ---------------------------------------------------------------- HTTP client
var port = FreePort();
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
var tlsPort = FreePort();
using var certificate = SelfSigned();
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, port);
    options.Listen(IPAddress.Loopback, tlsPort, listen => listen.UseHttps(certificate));
});
var server = builder.Build();
var flaky = 0;
server.Run(async context =>
{
    var request = context.Request;
    using var reader = new StreamReader(request.Body);
    var body = await reader.ReadToEndAsync();
    switch (request.Path.Value)
    {
        case "/repo":
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"Name\":\"laranet\",\"Stars\":24}");
            break;
        case "/echo":
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(new JsonObject
            {
                ["method"] = request.Method,
                ["type"] = request.ContentType,
                ["auth"] = request.Headers.Authorization.ToString(),
                ["body"] = body,
            }.ToJsonString());
            break;
        case "/moved":
            context.Response.StatusCode = 302;
            context.Response.Headers.Location = "/repo";
            break;
        case "/flaky":
            context.Response.StatusCode = Interlocked.Increment(ref flaky) < 3 ? 503 : 200;
            await context.Response.WriteAsync("try " + flaky);
            break;
        case "/bomb":
            // 4 MiB of zeros, gzipped to a few KiB: the limit counts the decompressed bytes.
            context.Response.Headers.ContentEncoding = "gzip";
            await using (var gzip = new GZipStream(context.Response.Body, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                var zeros = new byte[64 * 1024];
                for (var i = 0; i < 64; i++)
                    await gzip.WriteAsync(zeros);
            }
            break;
        case "/slow":
            await Task.Delay(3000);
            await context.Response.WriteAsync("late");
            break;
        default:
            context.Response.StatusCode = 404;
            break;
    }
});
await server.StartAsync();
var root = $"http://127.0.0.1:{port}";

var services = new ServiceCollection()
    .AddHttp(options => options.Client("local", request => request.BaseUrl(root).WithToken("proof-token")))
    .AddGate<ProofUser>(gate => gate
        .Before((user, ability) => user.Admin ? true : null)
        .Define("publish", user => user.Id == 1)
        .DefineAllowingGuests("browse", user => true))
    .AddPolicy<ProofUser, ProofPost, ProofPostPolicy>()
    .AddExceptionHandling()
    .BuildServiceProvider();
var http = services.GetRequiredService<HttpFactory>();

var repo = await http.GetAsync(root + "/repo");
Check(repo.Successful() && repo.Json(ProofJson.Default.ProofRepo) == new ProofRepo("laranet", 24), "GET reads JSON through a source-generated context");
Check(repo.Json("Stars")!.GetValue<int>() == 24, "dot-path JSON");

var posted = await http.Client("local").PostAsync("/echo", new ProofRepo("x", 1), ProofJson.Default.ProofRepo);
Check(posted["body"]!.GetValue<string>() == "{\"Name\":\"x\",\"Stars\":1}" && posted["type"]!.GetValue<string>() == "application/json", "POST writes JSON through a source-generated context");
Check(posted["auth"]!.GetValue<string>() == "Bearer proof-token", "named client with a base URL and a token");

var form = await http.AsForm().PostAsync(root + "/echo", new Dictionary<string, object?> { ["name"] = "a b", ["tags"] = new object[] { "x", "y" } });
Check(form["body"]!.GetValue<string>() == "name=a+b&tags%5B0%5D=x&tags%5B1%5D=y", "form body as http_build_query writes it");

var dictionary = await http.PostAsync(root + "/echo", new Dictionary<string, object?> { ["path"] = "/a", ["n"] = 1.5 });
Check(dictionary["body"]!.GetValue<string>() == "{\"path\":\"\\/a\",\"n\":1.5}", "dictionary JSON as json_encode writes it");

Check((await http.GetAsync(root + "/moved")).Json(ProofJson.Default.ProofRepo)?.Name == "laranet", "a redirect is followed");
Check((await http.Request().Retry(3, 10).GetAsync(root + "/flaky")).Status == 200 && flaky == 3, "a retry tries again");
try
{
    await http.Timeout(TimeSpan.FromMilliseconds(200)).GetAsync(root + "/slow");
    failures.Add("a timeout ends a slow request");
}
catch (ConnectionException)
{
}
try
{
    (await http.GetAsync(root + "/missing")).Throw();
    failures.Add("throw() on a 404");
}
catch (RequestException error)
{
    Check(error.Response.Status == 404, "RequestException carries the response");
}
var pool = await http.PoolAsync(p =>
{
    p.As("repo").Get(root + "/repo");
    p.As("echo").Post(root + "/echo", new Dictionary<string, object?> { ["a"] = 1 });
});
Check(pool.Keys.SequenceEqual(["repo", "echo"]) && pool["repo"].Ok() && pool["echo"]["method"]!.GetValue<string>() == "POST", "a pool keeps its order");

// TLS: a self-signed certificate is refused unless verification is turned off for the request.
try
{
    await http.GetAsync($"https://127.0.0.1:{tlsPort}/repo");
    failures.Add("a self-signed certificate is refused by default");
}
catch (ConnectionException)
{
}
Check((await http.Request().WithoutVerifying().GetAsync($"https://127.0.0.1:{tlsPort}/repo")).Json(ProofJson.Default.ProofRepo)?.Stars == 24, "WithoutVerifying accepts a self-signed certificate");

// DenyPrivateNetworks refuses loopback before a byte is sent.
try
{
    await http.Request().DenyPrivateNetworks().GetAsync(root + "/repo");
    failures.Add("DenyPrivateNetworks refuses loopback");
}
catch (ConnectionException)
{
}

// The decompressed size is limited: a small explicit limit, and the default lets 4 MiB through.
try
{
    await http.Request().MaxResponseSize(1024 * 1024).GetAsync(root + "/bomb");
    failures.Add("a gzip body over the limit is refused");
}
catch (Exception error) when (error is ResponseTooLargeException || error.InnerException is ResponseTooLargeException)
{
}
Check((await http.GetAsync(root + "/bomb")).Body().Length == 4 * 1024 * 1024, "a gzip body under the default limit is read whole");
await server.StopAsync();

// ---------------------------------------------------------------- The fake
using (var fake = LaraNet.Testing.Fakes.Http.Fake(services, [new("example.test/*", LaraNet.Testing.Fakes.Http.Response(new JsonObject { ["faked"] = true }, 201))]))
{
    var faked = await http.GetAsync("https://example.test/users");
    Check(faked.Status == 201 && faked["faked"]!.GetValue<bool>(), "a LaraNet.Testing fake answers");
    fake.AssertSent(request => request.Url == "https://example.test/users");
}

// ---------------------------------------------------------------- The exception handler through the kernel
const string maskedVariable = "M24_AOT_PROOF_SECRET";
const string maskedValue = "aot-proof-secret-value-4c1d";
Environment.SetEnvironmentVariable(maskedVariable, maskedValue);
foreach (var debug in new[] { true, false })
{
    var errorRouter = new RadixRouter();
    GeneratedRouteRegistry.MapRoutes(errorRouter);
    var errorServices = new ServiceCollection();
    GeneratedRouteRegistry.RegisterControllers(errorServices);
    errorServices.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["debug"] = debug } }));
    errorServices.AddSingleton(new ApplicationEnvironment("local"));
    errorServices.AddExceptionHandling();
    await using var errorProvider = errorServices.BuildServiceProvider();
    var kernel = new HttpKernel(errorProvider, errorRouter);
    foreach (var path in new[] { "/boom", "/boom-page" })
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.Headers.Accept = "application/json";
        context.Response.Body = new MemoryStream();
        await kernel.HandleAsync(new Request(context.Request), default, context.Response);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var what = $"{path} with debug {(debug ? "on" : "off")}";
        Check(context.Response.StatusCode == 500, what + " answers 500");
        Check(!text.Contains(maskedValue), what + " hides a secret environment value");
        if (path == "/boom")
            Check(debug ? text.Contains("\"exception\"") && text.Contains("ProofBoom") : text.Contains("\"message\": \"Server Error\"") && !text.Contains("ProofBoom"), what + " renders the right JSON");
        else
            Check(debug ? text.Contains("<!DOCTYPE html>", StringComparison.OrdinalIgnoreCase) && text.Contains("ProofBoom") && text.Contains("&lt;b&gt;") : !text.Contains("ProofBoom"), what + " renders the right page");
    }
}
Environment.SetEnvironmentVariable(maskedVariable, null);

// ---------------------------------------------------------------- Crypt
// Laravel 12 (PHP 8.4): Crypt::encryptString('hello'), Crypt::encrypt([...]) and a payload of the previous key.
var cbc = Encrypter.FromAppKey("base64:AgkQFx4lLDM6QUhPVl1ka3J5gIeOlZyjqrG4v8bN1Ns=", ["base64:Zm10e4KJkJeepayzusHIz9bd5Ovy+QAHDhUcIyoxOD8="], "aes-256-cbc");
Check(cbc.DecryptString("eyJpdiI6ImpubHNCSkZDWEtvVkJndlMyRnlDblE9PSIsInZhbHVlIjoicWJ4eDh6OXpISUZKci82azBxditlQT09IiwibWFjIjoiOGU5N2M3YWRmNWI3Njc4OWU4NWQ2MjQwYmRiZGEzMjk1ZDFiNDgyNDY1YWY0MTVlYjIwOWJlNjYzNDhiOGJkZSIsInRhZyI6IiJ9") == "hello", "Laravel CBC payload decrypts");
Check(cbc.DecryptString("eyJpdiI6InNreDBkRnFGVEpXVkdGWWEyeG9wcmc9PSIsInZhbHVlIjoicjhpcndOc2pRa2E0MVMyN1NUbHREdHF5R2NMTW0wU0R2dWJXaHd0QUVxZz0iLCJtYWMiOiI3ODE3Njc2OTVhMzRhZDBjMjNhNmJhOTNmNGUzMWQ1OTI4NmZhM2I2YTQwOTk1MmVlZTY1ZTE2MjFmYzlhZmQ2IiwidGFnIjoiIn0=") == "/slashes/ and \"quotes\" & <tags>", "a previous key decrypts");
var value = cbc.Decrypt("eyJpdiI6IjhOMzRvT1pKdXJXQ3FWTU51RDFXWnc9PSIsInZhbHVlIjoidFh2ZFd2QS82a20vUWsxVmROTjc5ZDV2RnA4enVRWkNEbllqbEl4Y2JseVNEOEp6MmRpcXIrdmpkL0xsajhWOFI0MjROU1NMNzlZUW1EYTNzdnNKUEE9PSIsIm1hYyI6ImFjYzFiZGE5NzE5YzI3YzhkYmJmZWE3OTI0NWRmN2NkMDVlZjg0OThkZWVjMTA0NzIyNWY4ZDY4MTVlYzgwODUiLCJ0YWciOiIifQ==") as PhpArray;
Check(value is not null && Equals(value["a"], 1L) && Encoding.UTF8.GetString(PhpSerializer.Serialize(value)) == "a:2:{s:1:\"a\";i:1;s:1:\"b\";a:3:{i:0;b:1;i:1;N;i:2;d:2.5;}}", "a serialized Laravel array round-trips");
var gcm = Encrypter.FromAppKey("base64:BAsSGSAnLjU8Q0pRWF9mbXR7gomQl56lrLO6wcjP1t0=", null, "aes-256-gcm");
Check(gcm.DecryptString("eyJpdiI6Ik1JWEtHUVpWU0gvYlJDRHgiLCJ2YWx1ZSI6ImsxOGorVVU9IiwibWFjIjoiIiwidGFnIjoiYUNrN0lraUhLbnN1R01YeEVHRFpBdz09In0=") == "hello", "Laravel GCM payload decrypts");
Check(gcm.DecryptString(gcm.EncryptString("round trip")) == "round trip" && cbc.DecryptString(cbc.EncryptString("é")) == "é", "LaraNet payloads decrypt");
try
{
    // Flip the MAC's first hex digit: always a change, whatever the random IV.
    var payload = JsonNode.Parse(Convert.FromBase64String(cbc.EncryptString("x")))!.AsObject();
    var mac = payload["mac"]!.GetValue<string>();
    payload["mac"] = (mac[0] == '0' ? '1' : '0') + mac[1..];
    cbc.DecryptString(Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToJsonString())));
    failures.Add("a tampered payload is refused");
}
catch (DecryptException)
{
}

// ---------------------------------------------------------------- Gates and the handler
var admin = new ProofUser(9, true);
var author = new ProofUser(1, false);
var reader2 = new ProofUser(2, false);
Check(services.GateFor(author).Allows("publish") && services.GateFor(reader2).Denies("publish"), "a defined ability");
Check(services.GateFor(admin).Allows("publish"), "a before hook");
Check(services.GateFor(null).Allows("browse") && services.GateFor(null).Denies("publish"), "guests");
Check(services.GateFor(author).Allows("update", new ProofPost(1)) && services.GateFor(reader2).Denies("update", new ProofPost(1)), "a policy through the gate");
Check(services.GateFor(reader2).Inspect("update", new ProofPost(1)).Status == 404, "a policy's DenyAsNotFound");
try
{
    services.GateFor(reader2).Authorize("publish");
    failures.Add("Authorize throws for a denial");
}
catch (AuthorizationException denied)
{
    Check(denied.Message == "This action is unauthorized." && !ExceptionHandler.For(services).ShouldReport(denied), "an authorization exception is not reported");
}

if (failures.Count > 0)
{
    foreach (var failure in failures)
        Console.Error.WriteLine("FAILED: " + failure);
    return 1;
}
Console.WriteLine("M24 HTTP client, Crypt and gate AOT proof passed.");
return 0;

static X509Certificate2 SelfSigned()
{
    using var key = RSA.Create(2048);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder();
    names.AddIpAddress(IPAddress.Loopback);
    names.AddDnsName("localhost");
    request.CertificateExtensions.Add(names.Build());
    using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
}

static int FreePort()
{
    using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

public sealed record ProofRepo(string Name, int Stars);

public sealed class ProofBoomController
{
    [Get("/boom")]
    public Response Boom() => throw new InvalidOperationException("ProofBoom " + Environment.GetEnvironmentVariable("M24_AOT_PROOF_SECRET"));

    // The handler's HTML page, rendered on purpose: the kernel answers JSON outside the web group.
    [Get("/boom-page")]
    public async Task<Response> BoomPage(Request request)
    {
        var page = await ExceptionHandler.For(request.Services).RenderAsync(request,
            new InvalidOperationException("ProofBoom <b>" + Environment.GetEnvironmentVariable("M24_AOT_PROOF_SECRET")), html: true);
        return page;
    }
}

public sealed record ProofUser(int Id, bool Admin);

public sealed record ProofPost(int AuthorId);

public sealed class ProofPostPolicy : IResourcePolicy<ProofUser, ProofPost>
{
    public PolicyResult Authorize(ProofUser user, ProofPost post, string ability)
        => user.Id == post.AuthorId ? PolicyResult.Allow() : PolicyResult.DenyAsNotFound();
}

[JsonSerializable(typeof(ProofRepo))]
internal sealed partial class ProofJson : JsonSerializerContext;
