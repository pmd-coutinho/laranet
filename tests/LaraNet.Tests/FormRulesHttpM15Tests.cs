using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using Xunit;

namespace LaraNet.Tests;

public sealed record M15Line(string Sku, int Quantity);

// A JSON form with rules: nested wildcards, a custom message and an attribute name.
public sealed record M15OrderForm(string Email, List<M15Line> Lines, string? Note) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["email"] = "required|email",
        ["lines"] = "required|array|min:1|max:3",
        ["lines.*.sku"] = "required|alpha_dash|max:8",
        ["lines.*.quantity"] = "integer|between:1,99",
        ["note"] = "nullable|string|max:20",
    };

    public IReadOnlyDictionary<string, string> Messages() => new Dictionary<string, string> { ["lines.*.quantity.between"] = "Order 1 to 99 of :attribute." };

    public IReadOnlyDictionary<string, string> Attributes() => new Dictionary<string, string> { ["lines.*.sku"] = "SKU" };
}

public sealed class M15OrdersController
{
    public static int Calls;

    [Post("/m15/orders")]
    public Response Store([FromBody] M15OrderForm form, Request request)
    {
        Interlocked.Increment(ref Calls);
        var validated = request.Validated()!;
        return Response.Text(string.Join(",", validated.Keys) + "|" + form.Lines.Count);
    }
}

/// <summary>M15: a form with Rules() through the generated dispatcher, the 422 body, validated() and Precognition.</summary>
public sealed class FormRulesHttpM15Tests
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<HandlePrecognitiveRequests>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Post("/m15/orders", GeneratedDispatchers.M15OrdersController_Store);
            router.Post("/m15/precognitive", GeneratedDispatchers.M15OrdersController_Store,
                static services => services.GetRequiredService<HandlePrecognitiveRequests>());
        }))
        .Build();

    private static async Task<(int Status, string Body)> Post(Application app, string path, string body, Dictionary<string, string>? headers = null)
    {
        var response = await app.Kernel.HandleAsync(Request.Create("POST", path, body, headers), CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task ValidInput_ReachesTheAction_WithTheValidatedData()
    {
        await using var app = BuildApp();
        var (status, body) = await Post(app, "/m15/orders", """{"email":"a@b.co","lines":[{"sku":"ab-1","quantity":2}]}""");
        Assert.Equal(200, status);
        // note was null, so it is a missing key and not part of the validated data.
        Assert.Equal("email,lines|1", body);
    }

    [Fact]
    public async Task InvalidInput_IsA422WithLaravelsMessages()
    {
        await using var app = BuildApp();
        var before = Volatile.Read(ref M15OrdersController.Calls);
        var (status, body) = await Post(app, "/m15/orders",
            """{"email":"nope","lines":[{"sku":"a b","quantity":0},{"sku":"ok","quantity":5}],"note":"123456789012345678901"}""");
        Assert.Equal(422, status);
        var errors = JsonNode.Parse(body)!["errors"]!.AsObject();
        // Laravel appends the keys a wildcard expands to after the other rules.
        Assert.Equal(["email", "note", "lines.0.sku", "lines.0.quantity"], errors.Select(static e => e.Key));
        Assert.Equal("The email field must be a valid email address.", (string?)errors["email"]![0]);
        Assert.Equal("The SKU field must only contain letters, numbers, dashes, and underscores.", (string?)errors["lines.0.sku"]![0]);
        Assert.Equal("Order 1 to 99 of lines.0.quantity.", (string?)errors["lines.0.quantity"]![0]);
        Assert.Equal("The note field must not be greater than 20 characters.", (string?)errors["note"]![0]);
        Assert.Equal(before, Volatile.Read(ref M15OrdersController.Calls));
    }

    [Fact]
    public async Task AMissingRequiredMember_KeepsTheFrameworkMessage()
    {
        await using var app = BuildApp();
        var (status, body) = await Post(app, "/m15/orders", """{"lines":[]}""");
        Assert.Equal(422, status);
        var errors = JsonNode.Parse(body)!["errors"]!.AsObject();
        Assert.Equal("The email field is required.", (string?)Assert.Single(errors["email"]!.AsArray()));
        Assert.Equal("The lines field is required.", (string?)errors["lines"]![0]);
    }

    [Fact]
    public async Task Precognition_RunsOnlyTheRulesItIsAskedFor()
    {
        await using var app = BuildApp();
        var before = Volatile.Read(ref M15OrdersController.Calls);
        var headers = new Dictionary<string, string> { ["Precognition"] = "true", ["Accept"] = "application/json" };
        const string invalid = """{"email":"nope","lines":[{"sku":"a b","quantity":0}]}""";

        var (all, allBody) = await Post(app, "/m15/precognitive", invalid, headers);
        Assert.Equal(422, all);
        Assert.Equal(3, JsonNode.Parse(allBody)!["errors"]!.AsObject().Count);

        var (some, someBody) = await Post(app, "/m15/precognitive", invalid, new(headers) { ["Precognition-Validate-Only"] = "lines.*.quantity" });
        Assert.Equal(422, some);
        Assert.Equal(["lines.0.quantity"], JsonNode.Parse(someBody)!["errors"]!.AsObject().Select(static e => e.Key));

        var (two, twoBody) = await Post(app, "/m15/precognitive", invalid, new(headers) { ["Precognition-Validate-Only"] = "email,lines.*.sku" });
        Assert.Equal(422, two);
        Assert.Equal(["email", "lines.0.sku"], JsonNode.Parse(twoBody)!["errors"]!.AsObject().Select(static e => e.Key));
        Assert.Equal(before, Volatile.Read(ref M15OrdersController.Calls));
    }
}
