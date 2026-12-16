using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Validation.Internal;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

/// <summary>A list of codes over a pattern that needs backtracking (the reviewer's V1-1 probe).</summary>
public sealed record M15CodeListForm(List<string>? Items) : IFormRequest
{
    public RuleSet Rules() => new() { ["items.*"] = "regex:/^(a+)+(?!x)$/" };
}

public sealed class M15CodeListController
{
    [Post("/m15/review/regex-list")]
    public Response Store([FromBody] M15CodeListForm form) => Response.Text("ran");
}

/// <summary>
/// M15 review, Verification 1 (docs/evidence/m15-review/findings.md): V1-1, one regex time budget per validation run,
/// and V1-2, only generated dispatchers are trusted to stop a precognitive request. Each test fails without its fix.
/// The V1-1 tests assert what the budget did (how many backtracking matches ran, how many it refused), which does not
/// depend on how busy the machine is; the one wall-clock bound left is a generous guard far below the time without
/// the budget.
/// </summary>
public sealed class RegexBudgetM15Tests
{
    private static readonly string Catastrophic = new string('a', 30) + "!";

    // Each catastrophic match runs until its 25 ms timeout, so a 250 ms budget lets about 10 run, however slow the
    // machine is (a slower machine reaches each timeout in the same wall-clock time). Twice that leaves room for the
    // timeout's coarse clock; without the budget every item runs. A constant, so it does not move with the code.
    private const int MaxRan = 20;

    private static (Validator Validator, RegexBudget Budget) Run(ValidationArray data, RuleSet rules)
    {
        var observed = new ConcurrentQueue<RegexBudget>();
        RegexBudget.Observed.Value = observed;
        try
        {
            var validator = Validator.Make(data, rules);
            Assert.False(validator.Passes());
            return (validator, Assert.Single(observed));
        }
        finally
        {
            RegexBudget.Observed.Value = null;
        }
    }

    private static ValidationArray List(int count, Func<int, string> item)
    {
        var list = new ValidationArray(count);
        for (var i = 0; i < count; i++)
            list.Append(item(i));
        var data = new ValidationArray();
        data.Set("items", list);
        return data;
    }

    [Theory]
    [InlineData("regex:/^(a+)+\\1$/")]        // a backreference
    [InlineData("regex:/^(?=(a+)+$)/")]       // a lookahead
    [InlineData("not_regex:/^(a+)+\\1$/")]
    [InlineData("not_regex:/^(?=(a+)+$)/")]
    public void V1_1_HundredsOfCatastrophicItems_ShareOneBudget_AndAllFail(string rule)
    {
        // Was 100 ms per item: 200 items took 20 s. PHP's preg_match returns false on each, and both rules fail. A few
        // matches run until the budget is spent; the rest answer false without running.
        var (validator, budget) = Run(List(200, _ => Catastrophic), new RuleSet { ["items.*"] = rule });
        Assert.InRange(budget.Ran, 1, MaxRan);
        Assert.Equal(200 - budget.Ran, budget.Refused);
        Assert.Equal(200, validator.Errors.Keys.Count());
    }

    [Fact]
    public void V1_1_TheBudgetIsPerRun_AndASpentBudgetFailsEveryLaterBacktrackingMatch()
    {
        // 20 catastrophic items spend the budget (25 ms each); the valid item after them then fails without running,
        // as a preg_match that returns false. The next run starts with a full budget.
        var (validator, budget) = Run(List(21, i => i < 20 ? Catastrophic : "aaa"), new RuleSet { ["items.*"] = "regex:/^(a+)+(?!x)$/" });
        Assert.True(validator.Errors.Has("items.20"));
        Assert.InRange(budget.Ran, 1, MaxRan);
        Assert.Equal(21 - budget.Ran, budget.Refused);
        Assert.True(Validator.Make(List(1, _ => "aaa"), new RuleSet { ["items.*"] = "regex:/^(a+)+(?!x)$/" }).Passes());
    }

    [Fact]
    public void V1_1_AnOrdinaryRun_WithAFewBacktrackingMatches_IsUnaffected()
    {
        var rules = new RuleSet
        {
            ["code"] = "regex:/^(?=[A-Z]{3})[A-Z0-9-]+$/",
            ["slug"] = "not_regex:/(\\w+)-\\1/",
            ["items.*"] = "regex:/^(a+)+(?!x)$/",
        };
        var data = List(10, _ => "aaaa");
        data.Set("code", "ABC-123");
        data.Set("slug", "hello-world");
        var validator = Validator.Make(data, rules);
        Assert.True(validator.Passes(), string.Join("; ", validator.Errors.All()));

        data.Set("slug", "abc-abc");
        data.Set("code", "ab-1");
        var failing = Validator.Make(data, rules);
        Assert.False(failing.Passes());
        Assert.Equal(["code", "slug"], failing.Errors.Keys.OrderBy(static k => k, StringComparer.Ordinal));
    }

    [Fact]
    public async Task V1_1_AOneMegabyteBody_OfCatastrophicItems_IsA422_WithinTheBound()
    {
        // About 30,000 items: 50 minutes of regex time before the fix (12 minutes at today's 25 ms per match). The
        // request takes about a second, most of it reading the body and writing 30,000 messages, and has taken just over
        // five on a loaded machine: the bound leaves room for that and is still far below the time without the budget.
        await using var app = Application.Configure()
            .WithServices(GeneratedRouteRegistry.RegisterControllers)
            .WithRoutes(r => r.Map(router => router.Post("/m15/api/regex-list", GeneratedDispatchers.M15CodeListController_Store)))
            .Build();
        var body = new StringBuilder("{\"items\":[");
        var count = 0;
        while (body.Length < 1_000_000)
            body.Append(count++ == 0 ? "" : ",").Append('"').Append(Catastrophic).Append('"');
        body.Append("]}");
        var observed = new ConcurrentQueue<RegexBudget>();
        var watch = Stopwatch.StartNew();
        var send = Task.Run(async () =>
        {
            RegexBudget.Observed.Value = observed;
            return await app.Kernel.HandleAsync(
                Request.Create("POST", "/m15/api/regex-list", body.ToString(), new() { ["Content-Type"] = "application/json", ["Accept"] = "application/json" }),
                CancellationToken.None);
        });
        var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.True(finished == send, $"no answer after 60 s for {count} items");
        var response = await send;
        watch.Stop();
        Assert.Equal(422, response.StatusCode);
        var budget = Assert.Single(observed);
        Assert.InRange(budget.Ran, 1, MaxRan);
        Assert.Equal(count - budget.Ran, budget.Refused);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{count} items took {watch.Elapsed.TotalMilliseconds:F0} ms");
    }

    // ---------------------------------------------------------------------------------------------- V1-2

    private static ValueTask<Response> HandWritten(IServiceProvider services, Request request) => new(Response.Text("ran"));

    [Fact]
    public void V1_2_AHandWrittenHandler_CannotBeRegisteredAsAPrecognitionDispatcher()
    {
        Assert.Throws<ArgumentException>(() => Precognition.RegisterDispatcher(HandWritten));
        Assert.Throws<ArgumentException>(() => Precognition.RegisterDispatcher((_, _) => new ValueTask<Response>(Response.Text("ran"))));
        Assert.False(Precognition.InterceptsItself(HandWritten));
        // The generated dispatchers register themselves (module initializer) and stay trusted.
        Assert.True(Precognition.InterceptsItself(GeneratedDispatchers.M15CodeListController_Store));
    }

    [Fact]
    public async Task V1_2_TheRouterAnswersBeforeAHandWrittenHandler_EvenAfterATryToRegisterIt()
    {
        Assert.Throws<ArgumentException>(() => Precognition.RegisterDispatcher(HandWrittenCounter));
        await using var app = Application.Configure()
            .WithServices(static s => s.AddSingleton<HandlePrecognitiveRequests>())
            .WithRoutes(r => r.Map(router =>
            {
                static IMiddleware Precog(IServiceProvider services) => services.GetRequiredService<HandlePrecognitiveRequests>();
                router.Post("/m15/api/hand", HandWrittenCounter, Precog);
            }))
            .Build();
        var before = Volatile.Read(ref HandWrittenCalls);
        var response = await app.Kernel.HandleAsync(
            Request.Create("POST", "/m15/api/hand", "{}", new() { ["Precognition"] = "true", ["Content-Type"] = "application/json" }),
            CancellationToken.None);
        Assert.Equal(204, response.StatusCode);
        Assert.Equal(before, Volatile.Read(ref HandWrittenCalls));
    }

    private static int HandWrittenCalls;

    private static ValueTask<Response> HandWrittenCounter(IServiceProvider services, Request request)
    {
        Interlocked.Increment(ref HandWrittenCalls);
        return new(Response.Text("ran"));
    }
}
