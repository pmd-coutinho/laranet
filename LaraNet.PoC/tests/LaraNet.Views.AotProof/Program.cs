using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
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
    .WithServices(services => services.AddWeb())
    .WithRoutes(routes => routes.Map(router =>
    {
        router.Get("/", (_, _) => ValueTask.FromResult(Views_Pages_Home.Render(page)));
        // M10 phase 2: a view rendered for a web request (session, CSRF token, named route, old input, auth).
        router.Web().Group(web =>
        {
            web.Get("/form", static (_, request) => ValueTask.FromResult(Views_Pages_Form.Render(request))).Name("form");
            web.Put("/form", static (_, _) => ValueTask.FromResult(Response.Text("saved")));
        });
    }))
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

using (var form = await client.GetAsync($"http://127.0.0.1:{port}/form"))
{
    var html = await form.Content.ReadAsStringAsync();
    var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"_token\" value=\"([^\"]+)\"");
    var expectedForm = $"<form method=\"post\" action=\"/form\"><input type=\"hidden\" name=\"_token\" value=\"{token.Groups[1].Value}\">" +
        "<input type=\"hidden\" name=\"_method\" value=\"PUT\"><input name=\"title\" value=\"Untitled\"></form>\n<p>guest</p>";
    if ((int)form.StatusCode != 200 || !token.Success || token.Groups[1].Value.Length < 20 || html.TrimEnd() != expectedForm)
    {
        Console.Error.WriteLine($"web view differs: HTTP {(int)form.StatusCode}\n{html}");
        return 1;
    }
}
using (var forged = await client.PostAsync($"http://127.0.0.1:{port}/form", new FormUrlEncodedContent([new("_method", "PUT")])))
{
    if ((int)forged.StatusCode != 419)
    {
        Console.Error.WriteLine($"POST without a CSRF token: HTTP {(int)forged.StatusCode}, expected 419");
        return 1;
    }
}
stop.Cancel();
await server;
Console.WriteLine("OK: layout, component, loop, stack and @json rendered, and a web view with @csrf, @method, route(), old(), @error and @auth (419 without a token), under " +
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
