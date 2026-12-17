using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using LaraNet.Validation.AotProof;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

// M15: validation under Native AOT. A JSON form request with Rules() (nested arrays, wildcards, a typed Rule.In and a
// regex) through the generated dispatcher and Kestrel; a multipart upload checked with a file rule (image, dimensions,
// size) and wildcard rules on bracketed fields; a generated multipart form request binding file arrays under PHP's
// keys; and a direct Validator over rules whose engines are ports (email,
// URL, dates, UUID, time zones, JSON, IP). Exits 0 only when every answer is the expected one.
var port = FreePort();
var app = Application.Configure()
    .WithServices(services =>
    {
        GeneratedRouteRegistry.RegisterControllers(services);
        services.AddWeb();
    })
    .WithRoutes(routes => routes.Map(router =>
    {
        router.Post("/orders", GeneratedDispatchers.OrdersController_Store);
        router.Post("/avatars", static (_, request) => AvatarEndpoint.StoreAsync(request));
        router.Post("/gallery", GeneratedDispatchers.GalleryController_Store);
    }))
    .Build();

using var stop = new CancellationTokenSource();
var server = app.RunAsync(port, stop.Token);
using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

// 1. A valid order reaches the action, which echoes the validated keys.
HttpResponseMessage? first = null;
for (var attempt = 0; attempt < 100 && first is null; attempt++)
{
    try
    {
        first = await client.PostAsync("/orders", Json("""{"email":"ada@example.com","lines":[{"sku":"ab-1","quantity":2,"options":["gift"]}],"priority":"high"}"""));
    }
    catch (HttpRequestException)
    {
        await Task.Delay(100);
    }
}
Check(first is { StatusCode: HttpStatusCode.OK }, $"valid order: {first?.StatusCode} {(first is null ? "" : await first.Content.ReadAsStringAsync())}");
Check(await first!.Content.ReadAsStringAsync() == "email,priority,lines", "validated keys: " + await first.Content.ReadAsStringAsync());

// 2. An invalid order is a 422 with Laravel's messages, keyed by the expanded wildcard paths.
using (var invalid = await client.PostAsync("/orders", Json("""{"email":"not an email","lines":[{"sku":"bad sku","quantity":0,"options":["gift","gift"]},{"sku":"ok","quantity":3}],"priority":"urgent"}""")))
{
    Check(invalid.StatusCode == HttpStatusCode.UnprocessableEntity, "invalid order status " + invalid.StatusCode);
    var errors = JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!["errors"]!.AsObject();
    Expect(errors, "email", "The email field must be a valid email address.");
    Expect(errors, "priority", "The selected priority is invalid.");
    Expect(errors, "lines.0.sku", "The SKU field format is invalid.");
    Expect(errors, "lines.0.quantity", "The lines.0.quantity field must be at least 1.");
    Expect(errors, "lines.0.options.0", "The lines.0.options.0 field has a duplicate value.");
    Check(errors.Count == 6, "error count " + errors.ToJsonString());
}

// 3. A missing body member is the framework's required message; an empty list fails min.
using (var missing = await client.PostAsync("/orders", Json("""{"lines":[]}""")))
{
    var errors = JsonNode.Parse(await missing.Content.ReadAsStringAsync())!["errors"]!.AsObject();
    Expect(errors, "email", "The email field is required.");
    Expect(errors, "lines", "The lines field is required.");
}

// 4. A multipart upload: a real PNG passes image|dimensions|max; a text file named .png fails image.
var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
using (var ok = await client.PostAsync("/avatars", Upload(png, "me.png", ("tags[]", "a"), ("tags[]", "b"))))
    Check(ok.StatusCode == HttpStatusCode.OK && await ok.Content.ReadAsStringAsync() == "stored me.png (70 bytes, image/png)", "avatar ok: " + await ok.Content.ReadAsStringAsync());
using (var bad = await client.PostAsync("/avatars", Upload("not an image"u8.ToArray(), "fake.png", ("tags[]", "a"), ("tags[]", "a"))))
{
    Check(bad.StatusCode == HttpStatusCode.UnprocessableEntity, "fake avatar status " + bad.StatusCode);
    var errors = JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["errors"]!.AsObject();
    Expect(errors, "avatar", "The avatar field must be an image.");
    Expect(errors, "tags.0", "The tags.0 field has a duplicate value.");
}

// 5. A generated multipart form request with file arrays (IFormFile[] and IReadOnlyList<ValidationFile>) bound under
// PHP's keys: [] and indexed keys bind in order, photos.* errors use the PHP key, and a deeper name is a 422.
using (var ok = await client.PostAsync("/gallery", Gallery(("photos[]", "a.png", png), ("photos[5]", "b.png", png), ("docs[x]", "d.txt", "doc"u8.ToArray()))))
    Check(ok.StatusCode == HttpStatusCode.OK && await ok.Content.ReadAsStringAsync() == "Trip:a.png,b.png:d.txt", "gallery ok: " + await ok.Content.ReadAsStringAsync());
using (var bad = await client.PostAsync("/gallery", Gallery(("photos[]", "a.png", png), ("photos[a]", "fake.png", "not an image"u8.ToArray()), ("docs[]", "d.txt", "doc"u8.ToArray()))))
{
    Check(bad.StatusCode == HttpStatusCode.UnprocessableEntity, "fake gallery photo status " + bad.StatusCode);
    var errors = JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["errors"]!.AsObject();
    Expect(errors, "photos.a", "The photos.a field must be an image.");
    Check(errors.Count == 1, "gallery errors " + errors.ToJsonString());
}
using (var nested = await client.PostAsync("/gallery", Gallery(("photos[][x]", "a.png", png), ("docs[]", "d.txt", "doc"u8.ToArray()))))
{
    Check(nested.StatusCode == HttpStatusCode.UnprocessableEntity, "nested gallery photo status " + nested.StatusCode);
    Check((await nested.Content.ReadAsStringAsync()).Contains("photos[][x]", StringComparison.Ordinal), "nested gallery error: " + await nested.Content.ReadAsStringAsync());
}

// 6. The ported engines, directly.
var data = new ValidationArray();
data.Set("email", "\"quoted local\"@example.com");
data.Set("url", "https://例え.jp/path?q=1");
data.Set("when", "2999-06-01 10:00");
data.Set("day", "2026-02-30");
data.Set("uuid", "0f8fad5b-d9cb-469f-a165-70867728950e");
data.Set("zone", "Europe/Lisbon");
data.Set("json", "{\"a\":[1,2]}");
data.Set("ip", "2001:db8::1");
data.Set("pattern", "Café");
var direct = Validator.Make(data, new RuleSet
{
    ["email"] = "email:rfc",
    ["url"] = "url",
    ["when"] = "date|after:next monday",
    ["day"] = "date",
    ["uuid"] = "uuid:4",
    ["zone"] = "timezone:per_country,PT",
    ["json"] = "json",
    ["ip"] = "ipv6",
    ["pattern"] = ["regex:/^\\w+$/u"],
});
Check(direct.Errors.Keys.SequenceEqual(["day"]), "direct rules: " + string.Join("; ", direct.Errors.All()));
Check(direct.Errors.First("day") == "The day field must be a valid date.", "direct day message");

stop.Cancel();
await server;
Console.WriteLine("OK: a form request with nested wildcard rules (JSON), a multipart upload with a file rule, file arrays bound under PHP's keys, and the ported rule engines validate with Laravel's messages under Native AOT");
return 0;

static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

static MultipartFormDataContent Upload(byte[] bytes, string name, params (string Key, string Value)[] fields)
{
    var content = new MultipartFormDataContent();
    var file = new ByteArrayContent(bytes);
    file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    content.Add(file, "avatar", name);
    foreach (var (key, value) in fields)
        content.Add(new StringContent(value), key);
    return content;
}

static MultipartFormDataContent Gallery(params (string Key, string Name, byte[] Bytes)[] files)
{
    var content = new MultipartFormDataContent { { new StringContent("Trip"), "title" } };
    foreach (var (key, name, bytes) in files)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, key, name);
    }
    return content;
}

static void Expect(JsonObject errors, string key, string message)
    => Check(errors[key] is JsonArray list && (string?)list[0] == message, $"{key}: expected '{message}', got {errors[key]?.ToJsonString() ?? "nothing"}");

static void Check(bool condition, string what)
{
    if (condition)
        return;
    Console.Error.WriteLine("FAILED: " + what);
    Environment.Exit(1);
}

// A port the OS picks (bound to port 0, read, released), so a proof run never collides with a test run.
static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Any, 0); // the app listens on every interface
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

namespace LaraNet.Validation.AotProof
{
    public sealed record OrderLine(string Sku, int Quantity, List<string>? Options);

    public sealed record OrderForm(string Email, List<OrderLine> Lines, string Priority) : IFormRequest
    {
        public RuleSet Rules() => new()
        {
            ["email"] = "required|email",
            ["priority"] = ["required", Rule.In("low", "normal", "high")],
            ["lines"] = "required|array|min:1|max:5",
            ["lines.*.sku"] = ["required", "regex:/^[a-z0-9-]+$/"],
            ["lines.*.quantity"] = "required|integer|min:1",
            ["lines.*.options.*"] = "string|distinct",
        };

        public IReadOnlyDictionary<string, string> Attributes() => new Dictionary<string, string> { ["lines.*.sku"] = "SKU" };
    }

    public sealed class OrdersController
    {
        [Post("/orders")]
        public Response Store([FromBody] OrderForm form, Request request)
            => Response.Text(string.Join(",", request.Validated()!.Keys));
    }

    public static class AvatarEndpoint
    {
        private static readonly RuleSet Rules = new()
        {
            ["avatar"] = ["required", Rule.ImageFile(), "dimensions:min_width=1,max_width=100", "max:64"],
            ["tags"] = "array|max:3",
            ["tags.*"] = "string|distinct",
        };

        public static async ValueTask<Response> StoreAsync(Request request)
        {
            var form = await request.Raw!.ReadFormAsync(request.Aborted);
            var validator = Validator.Make(FormValidationData.FromForm(form), Rules);
            if (validator.Fails())
                return Response.ValidationFailed(validator.Errors.ToDictionary());
            var avatar = (ValidationFile)validator.Validated()["avatar"]!;
            return Response.Text($"stored {avatar.ClientOriginalName} ({avatar.Size} bytes, {avatar.MimeType})");
        }
    }

    public sealed record GalleryForm(string Title, IFormFile[] Photos, IReadOnlyList<ValidationFile> Docs) : IFormRequest
    {
        public RuleSet Rules() => new()
        {
            ["title"] = "required|string",
            ["photos"] = "required|array|max:3",
            ["photos.*"] = "image",
            ["docs"] = "required|array",
            ["docs.*"] = "file|max:64",
        };
    }

    public sealed class GalleryController
    {
        [Post("/gallery")]
        public Response Store([FromBody] GalleryForm form)
            => Response.Text($"{form.Title}:{string.Join(",", form.Photos.Select(static p => p.FileName))}:{string.Join(",", form.Docs.Select(static d => d.ClientOriginalName))}");
    }

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(OrderForm))]
    internal sealed partial class ProofJsonContext : JsonSerializerContext;
}
