using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>M15's order form behind its own counter, so this test never races M15's.</summary>
public sealed class M25PrecognitiveController
{
    public static int Calls;

    [Post("/m25/orders")]
    public Response Store([FromBody] M15OrderForm form)
    {
        Interlocked.Increment(ref Calls);
        return Response.Text("stored " + form.Lines.Count);
    }
}

/// <summary>
/// M25 review: the <c>precognitive</c> alias (Laravel's <c>HandlePrecognitiveRequests</c>) by name on a route group,
/// without <c>AddInertia</c> or a registration in code: the action never runs for a precognitive request, a valid one
/// is a 204 with <c>Precognition-Success</c>, an invalid one a 422, and every answer varies on <c>Precognition</c>.
/// </summary>
public sealed class PrecognitiveAliasM25Tests
{
    private static Application BuildApp() => Application.Configure()
        .WithServices(static s => GeneratedRouteRegistry.RegisterControllers(s))
        .WithRoutes(static r => r.Map(static router =>
            router.Middleware("precognitive").Group(static g => g.Post("/m25/orders", GeneratedDispatchers.M25PrecognitiveController_Store))))
        .Build();

    private static Task<Response> Post(Application app, string body, bool precognitive, string? only = null)
    {
        var headers = new Dictionary<string, string> { ["Accept"] = "application/json" };
        if (precognitive)
            headers["Precognition"] = "true";
        if (only is not null)
            headers["Precognition-Validate-Only"] = only;
        return app.Kernel.HandleAsync(Request.Create("POST", "/m25/orders", body, headers), CancellationToken.None).AsTask();
    }

    [Fact]
    public async Task ThePrecognitiveAliasValidatesWithoutRunningTheAction()
    {
        await using var app = BuildApp();
        const string valid = """{"email":"a@b.co","lines":[{"sku":"ab-1","quantity":2}]}""";
        const string invalid = """{"email":"nope","lines":[{"sku":"ab-1","quantity":2}]}""";
        var before = Volatile.Read(ref M25PrecognitiveController.Calls);

        var success = await Post(app, valid, precognitive: true);
        Assert.Equal(204, success.StatusCode);
        Assert.Equal("true", success.GetHeader("Precognition"));
        Assert.Equal("true", success.GetHeader("Precognition-Success"));
        Assert.Contains("Precognition", success.GetHeader("Vary") ?? string.Empty, StringComparison.Ordinal);

        var failed = await Post(app, invalid, precognitive: true);
        Assert.Equal(422, failed.StatusCode);
        Assert.Equal("true", failed.GetHeader("Precognition"));

        // Only the fields asked for: the invalid email is not one of them, so the answer is a success.
        var partial = await Post(app, invalid, precognitive: true, only: "lines.*.sku");
        Assert.Equal(204, partial.StatusCode);
        Assert.Equal(before, Volatile.Read(ref M25PrecognitiveController.Calls));

        // An ordinary request runs the action and still varies on Precognition.
        var real = await Post(app, valid, precognitive: false);
        Assert.Equal(200, real.StatusCode);
        Assert.Null(real.GetHeader("Precognition"));
        Assert.Contains("Precognition", real.GetHeader("Vary") ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(before + 1, Volatile.Read(ref M25PrecognitiveController.Calls));
    }
}
