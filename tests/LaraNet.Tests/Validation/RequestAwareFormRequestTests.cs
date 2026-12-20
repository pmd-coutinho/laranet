using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using Xunit;

namespace LaraNet.Tests.Validation;

public sealed class RequestAwareFormRequestTests
{
    internal sealed record DynamicCodeForm(string Code) : IFormRequest
    {
        public RuleSet? Rules(Request request)
        {
            var requiredPrefix = request.Query("prefix") ?? "OK";
            return new RuleSet
            {
                ["code"] = $"required|starts_with:{requiredPrefix}",
            };
        }
    }

    [Fact]
    public async Task Rules_With_Request_Overload_Is_Invoked_Per_Request()
    {
        var results = new List<string>();
        var app = Application.Configure()
            .WithRoutes(routes => routes.Map(router =>
            {
                router.Get("/check", (_, req) =>
                {
                    var form = new DynamicCodeForm("ALPHA-123");
                    try
                    {
                        var errors = LocalizedValidation.Run(form, req);
                        var outcome = errors is null ? "ok" : "fail:" + string.Join(",", errors.Keys);
                        results.Add(outcome);
                        return ValueTask.FromResult(Response.Text(outcome));
                    }
                    catch (Exception ex)
                    {
                        results.Add("ex:" + ex.Message);
                        return ValueTask.FromResult(Response.Text(ex.Message, 500));
                    }
                });
            }))
            .Build();

        var resA = await app.Kernel.HandleAsync(Request.Create("GET", "/check", query: new() { ["prefix"] = "ALPHA" }), CancellationToken.None);
        var resB = await app.Kernel.HandleAsync(Request.Create("GET", "/check", query: new() { ["prefix"] = "BETA" }), CancellationToken.None);

        Assert.Equal(200, resA.StatusCode);
        Assert.Equal(200, resB.StatusCode);
        Assert.Equal(["ok", "fail:code"], results);
    }

    [Fact]
    public async Task Redirect_WithErrors_Supports_Named_Error_Bag()
    {
        string? observedBag = null;
        string? observedMsg = null;

        var app = Application.Configure()
            .WithServices(s => s.AddWeb())
            .WithRoutes(routes => routes.Map(router =>
            {
                router.Web().Group(web =>
                {
                    web.Get("/trigger", (_, req) =>
                    {
                        var resp = Redirect.To("/settings/security")
                            .WithErrors(req, new Dictionary<string, string[]> { ["code"] = ["Invalid code."] }, bag: "confirmTwoFactorAuthentication");
                        observedBag = req.Session().ErrorBag;
                        observedMsg = req.Session().Errors["code"][0];
                        return ValueTask.FromResult(resp);
                    });
                });
            }))
            .Build();

        var res = await app.Kernel.HandleAsync(Request.Create("GET", "/trigger"), CancellationToken.None);
        Assert.Equal(302, res.StatusCode);
        Assert.Equal("confirmTwoFactorAuthentication", observedBag);
        Assert.Equal("Invalid code.", observedMsg);
    }
}
