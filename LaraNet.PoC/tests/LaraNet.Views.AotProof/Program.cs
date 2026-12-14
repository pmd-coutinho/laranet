using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Views;
using LaraNet.Views.AotProof;

// Renders the page twice: to a string, and through LaraNet's kernel and Kestrel into the response PipeWriter.
// Exits 0 only when both match the expected HTML.
const string Expected = """
    <!DOCTYPE html>
    <html>
    <head><title>Tom &amp; &lt;Jerry&gt;</title><script>window.page = ["a{LT}b","c"];</script>
    </head>
    <body>
    <ul>
        <li class="item">1. a&lt;b</li>
        <li class="item last">2. c</li>
    </ul>
    <span class="badge" id="total">Items: 2</span>

    </body>
    </html>

    """;

var page = new HomePage("Tom & <Jerry>", ["a<b", "c"]);
var rendered = ViewRenderer.RenderToString(new Views_Pages_Home(page));
Check("string render", rendered);

var port = FreePort();
var app = Application.Configure()
    .WithRoutes(routes => routes.Map(router => router.Get("/", (_, _) => ValueTask.FromResult(Views_Pages_Home.Render(page)))))
    .Build();
using var stop = new CancellationTokenSource();
var server = app.RunAsync(port, stop.Token);
using var client = new HttpClient();
string? body = null;
for (var attempt = 0; attempt < 100 && body is null; attempt++)
{
    try
    {
        using var response = await client.GetAsync($"http://127.0.0.1:{port}/");
        Console.WriteLine($"HTTP {(int)response.StatusCode} {response.Content.Headers.ContentType}");
        body = await response.Content.ReadAsStringAsync();
    }
    catch (HttpRequestException)
    {
        await Task.Delay(20);
    }
}
Check("HTTP render", body ?? string.Empty);
stop.Cancel();
await server;
Console.WriteLine("OK: layout, component, loop, stack and @json rendered under " +
    // dotnet run of a PublishAot project already reports no dynamic code, so look for the managed assemblies instead.
    (File.Exists(Path.Combine(AppContext.BaseDirectory, "LaraNet.Core.dll")) ? "JIT (managed assemblies)" : "Native AOT (single native binary)"));
return 0;

static void Check(string what, string actual)
{
    // @json escapes '<' as \u003C.
    var expected = Expected.Replace("\r\n", "\n").Replace("{LT}", "\\u003C");
    if (actual == expected)
        return;
    Console.Error.WriteLine($"{what} differs.\n--- expected\n{expected}\n--- actual\n{actual}");
    Environment.Exit(1);
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

namespace LaraNet.Views.AotProof
{
    public sealed record HomePage(string Title, string[] Items);

    [JsonSerializable(typeof(string[]))]
    public sealed partial class ProofJsonContext : JsonSerializerContext;
}
