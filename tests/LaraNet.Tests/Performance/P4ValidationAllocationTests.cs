using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Generated;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Performance;

// The issue tracker's create form (samples/IssueTracker.LaraNet/Requests.cs, as ValidationBenchmarks copies it), with
// the sample's messages. Its Rules() is a RuleSet literal of constants, so the generator marks it constant.
public sealed record P4CreateIssueRequest(string Title, string? Description, string Priority) : IFormRequest
{
    private static readonly IReadOnlyDictionary<string, string> CustomMessages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["title.required"] = "The title field is required.",
        ["title"] = "The title must be between 3 and 120 characters.",
        ["description"] = "The description may not be greater than 2000 characters.",
        ["priority"] = "The priority must be one of: low, normal, high.",
        ["status"] = "The status must be one of: open, closed.",
        ["limit"] = "The limit must be an integer between 1 and 100.",
    };

    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|between:3,120",
        ["description"] = "nullable|string|max:2000",
        ["priority"] = ["required", Rule.In("low", "normal", "high")],
    };

    public IReadOnlyDictionary<string, string> Messages() => CustomMessages;

    public void PrepareForValidation(ValidationArray data)
    {
        if (data["title"] is string title)
            data.Set("title", title.Trim());
    }
}

// The publishing sample's draft edit form (UpdateDraftRequest) and the hand-written check it replaced
// (UpdatePostRequest.Validate), for the HTTP policy suite's validated PUT.
public sealed record P4RulesDraftForm(string Title, string Body) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "bail|required|not_regex:/\\x00/|max:200",
        ["body"] = "bail|present|not_regex:/\\x00/",
    };

    public void PrepareForValidation(ValidationArray data)
    {
        if (data["title"] is string text && text.Length > 0 && string.IsNullOrWhiteSpace(text))
            data.Set("title", string.Empty);
    }
}

public sealed record P4HandWrittenDraftForm(string Title, string Body) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Title))
            (errors ??= [])["title"] = ["A title is required."];
        else if (Title.Contains('\0'))
            (errors ??= [])["title"] = ["A title cannot contain a null character."];
        else if (Title.Length > 200 && (Title.Length > 400 || Title.EnumerateRunes().Count() > 200))
            (errors ??= [])["title"] = ["A title cannot exceed 200 characters."];
        if (Body is null)
            (errors ??= [])["body"] = ["A body is required."];
        else if (Body.Contains('\0'))
            (errors ??= [])["body"] = ["A body cannot contain a null character."];
        return errors;
    }
}

public sealed class P4DraftController
{
    [Put("/p4/rules/{slug}")]
    public Response Rules(string slug, [FromBody] P4RulesDraftForm form) => Response.Text(slug);

    [Put("/p4/hand/{slug}")]
    public Response Hand(string slug, [FromBody] P4HandWrittenDraftForm form) => Response.Text(slug);
}

/// <summary>
/// P4 (M15 revise): validation allocation against the hand-written checks it replaced. Bytes per operation on the
/// measuring thread, the minimum of three rounds after a warm-up, Release only (see P1AllocationRegressionTests).
/// </summary>
[Collection(P1AllocationCollection.Name)]
public sealed class P4ValidationAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 200;
    private const int Rounds = 3;

    private static long MeasurePerOp(int iterations, Action action)
    {
        // M25: whatever another test read from Context must not change what a request allocates here.
        using var isolated = LaraNet.Core.Logging.Context.IsolateForTests();
        var hooks = TestingHooks.Active;
        TestingHooks.Active = false;
        try
        {
            for (var i = 0; i < Warmup; i++)
                action();
            var best = long.MaxValue;
            for (var round = 0; round < Rounds; round++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                    action();
                best = Math.Min(best, (GC.GetAllocatedBytesForCurrentThread() - before) / iterations);
            }
            return best;
        }
        finally
        {
            TestingHooks.Active = hooks;
        }
    }

    [ReleaseOnlyFact]
    public void CreateIssueRequest_Passing_And_Failing_Allocation_Is_Bounded()
    {
        var valid = new P4CreateIssueRequest("Fix the login redirect", "Steps: sign in, open a draft, press back.", "high");
        var invalid = new P4CreateIssueRequest("  ", null, "urgent");

        var passing = MeasurePerOp(256, () => Assert.Null(FormValidation.Run(valid, ValidationMessages.Default)));
        var failing = MeasurePerOp(256, () => Assert.NotNull(FormValidation.Run(invalid, ValidationMessages.Default)));

        output.WriteLine($"P4 CreateIssueRequest passing={passing} B, failing={failing} B");
        // Before P4 (87d4303, this harness): 1,720 B passing, 12,328 B failing; after: 304 B and 1,752 B.
        Assert.True(passing <= 512, $"Passing validation allocated {passing} B (bound 512 B).");
        Assert.True(failing <= 3_000, $"Failing validation allocated {failing} B (bound 3,000 B).");
    }

    [ReleaseOnlyFact]
    public void Validated_Http_Request_Allocates_Within_512_Bytes_Of_The_Hand_Written_Check()
    {
        using var app = Application.Configure()
            .WithServices(GeneratedRouteRegistry.RegisterControllers)
            .WithRoutes(r => r.Map(router =>
            {
                router.Put("/p4/rules/{slug}", GeneratedDispatchers.P4DraftController_Rules);
                router.Put("/p4/hand/{slug}", GeneratedDispatchers.P4DraftController_Hand);
            }))
            .Build();
        const string body = """{"title":"Policy Edit 1","body":"Updated body text"}""";

        long Measure(string path) => MeasurePerOp(256, () =>
        {
            var response = app.Kernel.HandleAsync(Request.Create("PUT", path, body), CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(200, response.StatusCode);
        });

        var hand = Measure("/p4/hand/policy-draft-000001");
        var rules = Measure("/p4/rules/policy-draft-000001");
        var delta = rules - hand;
        output.WriteLine($"P4 validated PUT: hand-written={hand} B, rules={rules} B, delta={delta} B");
        // M15's keep criterion: within 512 B per request of the hand-written Validate() it replaced. Before P4
        // (87d4303, this harness): +3,312 B (1,624 B against 4,936 B); after: +320 B.
        Assert.True(delta <= 512, $"A validated request allocated {delta} B more than the hand-written check (bound 512 B).");
    }
}
