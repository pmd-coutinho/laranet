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

// Review probes for P4 through the generated dispatchers (LocalizedValidation.Run): a plannable constant form, and a
// form whose rules follow a static.
public sealed record P4HttpConstantForm(string Title, string? Size) : IFormRequest
{
    public RuleSet Rules() => new() { ["title"] = "required|string|max:5", ["size"] = ["required", Rule.In("s", "m")] };
}

public sealed record P4HttpVaryingForm(string Title) : IFormRequest
{
    public static string MaxRule = "max:5";

    public RuleSet Rules() => new() { ["title"] = ["required", MaxRule] };
}

public sealed class P4HttpController
{
    [Post("/p4/constant")]
    public Response Constant([FromBody] P4HttpConstantForm form, Request request)
        => Response.Text(string.Join(",", request.Validated()!.Keys));

    [Post("/p4/varying")]
    public Response Varying([FromBody] P4HttpVaryingForm form) => Response.Text("ok");
}

public sealed class ValidationConstantRulesHttpP4Tests
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<HandlePrecognitiveRequests>();
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Post("/p4/constant", GeneratedDispatchers.P4HttpController_Constant);
            router.Post("/p4/constant-precognitive", GeneratedDispatchers.P4HttpController_Constant,
                static services => services.GetRequiredService<HandlePrecognitiveRequests>());
            router.Post("/p4/varying", GeneratedDispatchers.P4HttpController_Varying);
        }))
        .Build();

    private static async Task<(int Status, string Body)> Post(Application app, string path, string body, Dictionary<string, string>? headers = null)
    {
        var response = await app.Kernel.HandleAsync(Request.Create("POST", path, body, headers ?? new() { ["Accept"] = "application/json" }), CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task A_Constant_Form_Keeps_Its_Messages_Order_And_Validated_Data_Once_Its_Plan_Is_Used()
    {
        await using var app = BuildApp();
        for (var i = 0; i < 3; i++)
        {
            var (status, body) = await Post(app, "/p4/constant", """{"title":"too long","size":"xl"}""");
            Assert.Equal(422, status);
            var errors = JsonNode.Parse(body)!["errors"]!.AsObject();
            Assert.Equal(["title", "size"], errors.Select(static e => e.Key));
            Assert.Equal("The title field must not be greater than 5 characters.", (string?)errors["title"]![0]);
            Assert.Equal("The selected size is invalid.", (string?)errors["size"]![0]);
            Assert.Equal((200, "title,size"), await Post(app, "/p4/constant", """{"title":"ok","size":"m"}"""));
        }
        Assert.True(FormValidationData.TryGetConstantPlan(new P4HttpConstantForm("x", null), out _, out _));
    }

    [Fact]
    public async Task Precognition_Validate_Only_Still_Filters_A_Constant_Form_After_Its_Plan_Is_Compiled()
    {
        await using var app = BuildApp();
        var headers = new Dictionary<string, string> { ["Precognition"] = "true", ["Accept"] = "application/json" };
        const string invalid = """{"title":"too long","size":"xl"}""";
        // Compile and use the constant plan first.
        Assert.Equal(422, (await Post(app, "/p4/constant", invalid)).Status);
        var (all, allBody) = await Post(app, "/p4/constant-precognitive", invalid, headers);
        Assert.Equal(422, all);
        Assert.Equal(["title", "size"], JsonNode.Parse(allBody)!["errors"]!.AsObject().Select(static e => e.Key));
        var (some, someBody) = await Post(app, "/p4/constant-precognitive", invalid, new(headers) { ["Precognition-Validate-Only"] = "size" });
        Assert.Equal(422, some);
        Assert.Equal(["size"], JsonNode.Parse(someBody)!["errors"]!.AsObject().Select(static e => e.Key));
    }

    [Fact]
    public async Task A_Varying_Form_Through_The_Dispatcher_Follows_A_Change_Of_Its_Rules()
    {
        await using var app = BuildApp();
        var original = P4HttpVaryingForm.MaxRule;
        try
        {
            Assert.Equal(422, (await Post(app, "/p4/varying", """{"title":"toolong"}""")).Status);
            P4HttpVaryingForm.MaxRule = "max:10";
            Assert.Equal((200, "ok"), await Post(app, "/p4/varying", """{"title":"toolong"}"""));
            P4HttpVaryingForm.MaxRule = "max:5";
            Assert.Equal(422, (await Post(app, "/p4/varying", """{"title":"toolong"}""")).Status);
        }
        finally
        {
            P4HttpVaryingForm.MaxRule = original;
        }
        Assert.False(FormValidationData.TryGetConstantPlan(new P4HttpVaryingForm("x"), out _, out _));
    }
}
