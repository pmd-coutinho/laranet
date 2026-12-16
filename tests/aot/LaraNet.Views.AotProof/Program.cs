using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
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
    .WithServices(services =>
    {
        services.AddWeb();
        // M14: lang/**/*.json embedded by the targets, read at startup with Utf8JsonReader.
        services.AddTranslator(options => options.AddAssembly(typeof(HomePage).Assembly));
    })
    .WithRoutes(routes => routes.Map(router =>
    {
        router.Get("/", (_, _) => ValueTask.FromResult(Views_Pages_Home.Render(page)));
        // M10 phase 2: a view rendered for a web request (session, CSRF token, named route, old input, auth).
        router.Web().Group(web =>
        {
            web.Get("/form", static (_, request) => ValueTask.FromResult(Views_Pages_Form.Render(request))).Name("form");
            web.Put("/form", static (_, _) => ValueTask.FromResult(Response.Text("saved")));
        });
        // M14: a view in the request's locale, chosen by SetLocale from Accept-Language.
        router.Web().Middleware<SetLocale>().Group(web =>
        {
            web.Get("/lang", static (_, request) => ValueTask.FromResult(Views_Pages_Lang.Render(request, "Ana"))).Name("lang");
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
foreach (var (language, expectedLang) in new[]
{
#if LARANET_ICU
    // M14 Verification 1: the ICU variant (-p:LaraNetIcu=true, InvariantGlobalization=false) loads the host's libicu.
    // The pt line is what PHP's intl (ICU 73.2) and Carbon print: conformance/m14-laravel/recorded/laravel.json
    // number#pt#2, #6, #41, #29 and #51, and fmt#pt#0#0.
    ("pt", "<p>Olá, Ana!</p><p>3 itens</p><p>O campo email é obrigatório.</p>\n<p>Olá <b>Ana&lt;x&gt;</b></p><p>1.234,5|2%|pt</p>\n" +
        "<p>-CHF\u00A01.234,50|R$\u00A012,50|-0%|terça-feira, 15 dezembro 2026|dezembro 2026</p>"),
    ("en", "<p>Hello, Ana!</p><p>3 items</p><p>The email field is required.</p>\n<p>Hi <b>Ana&lt;x&gt;</b></p><p>1,234.5|2%|en</p>\n" +
        "<p>-CHF\u00A01,234.50|R$12.50|-0%|Tuesday, 15 December 2026|December 2026</p>"),
#else
    // M14 review: __html keeps the line's markup and encodes the replacement. InvariantGlobalization is on, so
    // Number and dates format with the invariant culture in both locales; the LARANET_ICU variant checks ICU.
    ("pt", "<p>Olá, Ana!</p><p>3 itens</p><p>O campo email é obrigatório.</p>\n<p>Olá <b>Ana&lt;x&gt;</b></p><p>1,234.5|2\u00A0%|pt</p>\n" +
        "<p>(CHF\u00A01,234.50)|R$12.50|-0\u00A0%|Tuesday, 15 December 2026|December 2026</p>"),
    ("en", "<p>Hello, Ana!</p><p>3 items</p><p>The email field is required.</p>\n<p>Hi <b>Ana&lt;x&gt;</b></p><p>1,234.5|2\u00A0%|en</p>\n" +
        "<p>(CHF\u00A01,234.50)|R$12.50|-0\u00A0%|Tuesday, 15 December 2026|December 2026</p>"),
#endif
})
{
    using var message = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/lang");
    message.Headers.TryAddWithoutValidation("Accept-Language", language);
    using var localized = await client.SendAsync(message);
    var html = (await localized.Content.ReadAsStringAsync()).TrimEnd();
    if ((int)localized.StatusCode != 200 || html != expectedLang)
    {
        Console.Error.WriteLine($"localized view ({language}) differs: HTTP {(int)localized.StatusCode}\n{html}");
        return 1;
    }
}
stop.Cancel();
await server;
Console.WriteLine("OK: layout, component, loop, stack and @json rendered, a web view with @csrf, @method, route(), old(), @error and @auth (419 without a token), " +
    "and @lang/@choice/__()/__html() in pt and en from embedded JSON lines, with " +
#if LARANET_ICU
    "ICU pt formatting of numbers, currency and dates (host libicu), under " +
#else
    "invariant globalization, under " +
#endif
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
