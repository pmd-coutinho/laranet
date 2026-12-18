using System.Globalization;
using System.Text.Json;
using IssueTracker.Domain;
using IssueTracker.LaraNet;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using QueryString = Microsoft.AspNetCore.Http.QueryString;

namespace LaraNet.Tests;

// ---- Second strict [FromQuery] consumer: the issue tracker's GET /issues/search (samples/SPEC.md). The query type
// ---- is the sample's own file, linked into this project. A hand-parsed twin implements the same contract on a raw
// ---- Request, so every case runs against both and the two must answer byte for byte the same.

/// <summary>
/// Calls of <see cref="SecondConsumerSearchController"/>'s [FromQuery] action, one per app (a singleton each app
/// registers): a static counter raced with ApiAdoptionM19Tests, which calls the same action from another class.
/// </summary>
public sealed class SecondConsumerCalls
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Add() => Interlocked.Increment(ref _count);
}

public sealed class SecondConsumerSearchController(SecondConsumerCalls calls)
{
    /// <summary>Counts calls of the [FromQuery] action. The hand-parsed one is always called: it does its own checks.</summary>
    [Get("/second/search")]
    public Response Search([FromQuery] IssueSearchQuery query, IIssueStore store)
    {
        calls.Add();
        return Summary(store.Search(query.ToSearch()));
    }

    // The same contract without [FromQuery]: what the action has to do when it reads the query itself.
    [Get("/second/search-by-hand")]
    public Response SearchByHand(Request request, IIssueStore store)
    {
        Dictionary<string, string[]>? bindingErrors = null;
        var q = Single(request, "q", IssueRules.SearchTextInvalid, ref bindingErrors);
        var status = Single(request, "status", IssueRules.StatusInvalid, ref bindingErrors);
        var priority = Single(request, "priority", IssueRules.PriorityFilterInvalid, ref bindingErrors);
        var owner = Integer(request, "owner", IssueRules.OwnerInvalid, ref bindingErrors);
        var sort = Single(request, "sort", IssueRules.SortInvalid, ref bindingErrors);
        var page = Integer(request, "page", IssueRules.PageInvalid, ref bindingErrors);
        var perPage = Integer(request, "per_page", IssueRules.PerPageInvalid, ref bindingErrors);

        var errors = IssueRules.ValidateSearch(q, status, priority, owner, sort, page, perPage);
        if (bindingErrors is not null)
        {
            errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (key, messages) in bindingErrors)
                errors[key] = messages;
        }
        if (errors is not null)
            return Response.ValidationFailed(errors);

        return Summary(store.Search(IssueRules.ToSearch(q!, status, priority, owner, sort, page, perPage)));
    }

    private static string? Single(Request request, string key, string message, ref Dictionary<string, string[]>? errors)
    {
        var values = request.QueryValues(key);
        if (values.Count <= 1)
            return values.Count == 0 ? null : values[0] ?? string.Empty;
        (errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal))[key] = [message];
        return null;
    }

    private static int? Integer(Request request, string key, string message, ref Dictionary<string, string[]>? errors)
    {
        var value = Single(request, key, message, ref errors);
        if (value is null)
            return null;
        if (!value.Contains('\0') && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        (errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal))[key] = [message];
        return null;
    }

    private static Response Summary(IssueSearchPage page)
        => Response.Text($"{string.Join(",", page.Items.Select(static i => i.Id))}|{page.Page}|{page.PerPage}|{page.Total}");
}

public sealed class QueryBindingSecondConsumerTests
{
    private const string Typed = "/second/search";
    private const string ByHand = "/second/search-by-hand";

    private static readonly Dictionary<string, string[]> QRequired = new() { ["q"] = [IssueRules.SearchTextRequired] };
    private static readonly Dictionary<string, string[]> QInvalid = new() { ["q"] = [IssueRules.SearchTextInvalid] };
    private static readonly Dictionary<string, string[]> StatusInvalid = new() { ["status"] = [IssueRules.StatusInvalid] };
    private static readonly Dictionary<string, string[]> PriorityInvalid = new() { ["priority"] = [IssueRules.PriorityFilterInvalid] };
    private static readonly Dictionary<string, string[]> OwnerInvalid = new() { ["owner"] = [IssueRules.OwnerInvalid] };
    private static readonly Dictionary<string, string[]> SortInvalid = new() { ["sort"] = [IssueRules.SortInvalid] };
    private static readonly Dictionary<string, string[]> PageInvalid = new() { ["page"] = [IssueRules.PageInvalid] };
    private static readonly Dictionary<string, string[]> PerPageInvalid = new() { ["per_page"] = [IssueRules.PerPageInvalid] };

    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());
            s.AddSingleton<SecondConsumerCalls>();
        })
        // M25: these tests pin the binder itself; TrimStrings and ConvertEmptyStringsToNull (on by default) are tested in M25's.
        .WithMiddleware(m => m.Remove<LaraNet.Core.Http.Middleware.TrimStrings>().Remove<LaraNet.Core.Http.Middleware.ConvertEmptyStringsToNull>())
        .WithRoutes(r => r.Map(router =>
        {
            router.Get(Typed, GeneratedDispatchers.SecondConsumerSearchController_Search);
            router.Get(ByHand, GeneratedDispatchers.SecondConsumerSearchController_SearchByHand);
        }))
        .Build();

    private static async Task<(int Status, string Body)> Get(Application app, string path, string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query.Length == 0 ? "" : "?" + query);
        var response = await app.Kernel.HandleAsync(new Request(context.Request), CancellationToken.None);
        var output = new DefaultHttpContext();
        var stream = new MemoryStream();
        output.Response.Body = stream;
        await response.WriteToAsync(output.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    /// <summary>Both versions answer the same bytes. Returns the [FromQuery] version's answer.</summary>
    private static async Task<(int Status, string Body)> Both(Application app, string query)
    {
        var typed = await Get(app, Typed, query);
        var byHand = await Get(app, ByHand, query);
        Assert.True(typed == byHand, $"?{query}: [FromQuery] {typed} but by hand {byHand}");
        return typed;
    }

    public static TheoryData<string, string> Valid => new()
    {
        // query, expected "ids|page|perPage|total"
        { "q=seed&per_page=3", "200,199,198|1|3|200" },
        { "q=ISSUE%207", "79,78,77,76,75,74,73,72,71,70,7|1|20|11" },
        { "q=%20seed%20&per_page=2&page=100", "2,1|100|2|200" },
        { "q=seed&status=closed&priority=low,high&owner=1&sort=oldest&page=2&per_page=5", "33,39,45,51,57|2|5|33" },
        { "q=seed&priority=normal%2Chigh&sort=priority&per_page=4", "200,197,194,191|1|4|134" },
        { "q=seed&sort=priority&page=29&per_page=7", "12,9,6,3|29|7|200" },
        { "q=seed&page=1000", "|1000|20|200" },
        { "q=seed&owner=0002&per_page=2", "200,198|1|2|100" },
        { "Q=seed&PER_PAGE=1&unknown=x", "200|1|1|200" },
        { "q=no%20such%20title", "|1|20|0" },
    };

    [Theory]
    [MemberData(nameof(Valid))]
    public async Task ValidQueriesSearchTheSeededIssues(string query, string expected)
    {
        await using var app = BuildApp();
        Assert.Equal((200, expected), await Both(app, query));
    }

    public static TheoryData<string, Dictionary<string, string[]>> Invalid => new()
    {
        // Missing
        { "", QRequired },
        { "status=open", QRequired },
        // Empty values are values
        { "q=", QInvalid }, { "q=a&status=", StatusInvalid }, { "q=a&priority=", PriorityInvalid },
        { "q=a&owner=", OwnerInvalid }, { "q=a&sort=", SortInvalid }, { "q=a&page=", PageInvalid },
        { "q=a&per_page=", PerPageInvalid },
        // Repeated keys, including an empty entry and two equal values
        { "q=a&q=b", QInvalid }, { "q=a&q=", QInvalid }, { "q=&q=a", QInvalid },
        { "q=a&status=open&status=open", StatusInvalid }, { "q=a&priority=low&priority=high", PriorityInvalid },
        { "q=a&owner=1&owner=1", OwnerInvalid }, { "q=a&sort=newest&sort=oldest", SortInvalid },
        { "q=a&page=1&page=", PageInvalid }, { "q=a&per_page=1&per_page=1", PerPageInvalid },
        // Out of range
        { "q=" + new string('x', 101), QInvalid }, { "q=%20%20", QInvalid }, { "q=a&owner=0", OwnerInvalid },
        { "q=a&owner=-1", OwnerInvalid }, { "q=a&page=0", PageInvalid }, { "q=a&page=1001", PageInvalid },
        { "q=a&per_page=0", PerPageInvalid }, { "q=a&per_page=101", PerPageInvalid },
        // Wrong type or format
        { "q=a&owner=abc", OwnerInvalid }, { "q=a&owner=1.5", OwnerInvalid }, { "q=a&owner=%2B1", OwnerInvalid },
        { "q=a&owner=%201", OwnerInvalid }, { "q=a&owner=99999999999", OwnerInvalid }, { "q=a&page=abc", PageInvalid },
        { "q=a&status=Open", StatusInvalid }, { "q=a&sort=NEWEST", SortInvalid }, { "q=a&sort=relevance", SortInvalid },
        { "q=a&priority=LOW", PriorityInvalid }, { "q=a&priority=urgent", PriorityInvalid },
        { "q=a&priority=low,,high", PriorityInvalid }, { "q=a&priority=low,", PriorityInvalid },
        { "q=a&priority=low,%20high", PriorityInvalid },
        // NUL and other control characters
        { "q=a%00b", QInvalid }, { "q=a%09b", QInvalid }, { "q=a&owner=1%00", OwnerInvalid },
        { "q=a&page=%001", PageInvalid },
        // Every invalid key in one response
        { "owner=abc&sort=x&page=0&per_page=", Merge(QRequired, OwnerInvalid, SortInvalid, PageInvalid, PerPageInvalid) },
        { "q=a&q=b&status=x&priority=x&owner=0&sort=x&page=x&per_page=101",
            Merge(QInvalid, StatusInvalid, PriorityInvalid, OwnerInvalid, SortInvalid, PageInvalid, PerPageInvalid) },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task InvalidQueriesAre422WithOneMessagePerKey(string query, Dictionary<string, string[]> expected)
    {
        await using var app = BuildApp();
        var calls = app.Services.GetRequiredService<SecondConsumerCalls>();
        var before = calls.Count;

        var (status, body) = await Both(app, query);

        Assert.Equal(422, status);
        var errors = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(body)!["errors"];
        // The contract leaves key order open, so compare as sets of (key, messages).
        Assert.Equal(expected.OrderBy(static e => e.Key).Select(static e => (e.Key, string.Join("|", e.Value))),
            errors.OrderBy(static e => e.Key).Select(static e => (e.Key, string.Join("|", e.Value))));
        // The [FromQuery] action never ran: the counter belongs to this test's app.
        Assert.Equal(before, calls.Count);
    }

    [Fact]
    public async Task CombinedErrorsFollowTheBinderOrderNotDeclarationOrder()
    {
        // Validate()'s keys come first, then binding errors. A hand parser has to merge the same way to match bytes,
        // which is why SPEC.md leaves key order out of this contract.
        await using var app = BuildApp();
        var (_, body) = await Both(app, "owner=abc&sort=x&page=0&per_page=");
        Assert.Equal(
            """{"errors":{"q":["The q field is required."],"sort":["The sort must be one of: newest, oldest, priority."],"page":["The page must be an integer between 1 and 1000."],"owner":["The owner must be a positive integer."],"per_page":["The per_page must be an integer between 1 and 100."]}}""",
            body);
    }

    [Fact]
    public async Task RouteListingShowsTheSearchQueryAsAFormRequest()
    {
        await using var app = BuildApp();
        var route = Assert.Single(app.DescribeRoutes(), static r => r.Template == Typed);
        var query = Assert.Single(route.Parameters, static p => p.Source == "query");
        Assert.True(query.IsFormRequest);
    }

    private static Dictionary<string, string[]> Merge(params Dictionary<string, string[]>[] parts)
    {
        var merged = new Dictionary<string, string[]>();
        foreach (var part in parts)
        foreach (var (key, value) in part)
            merged[key] = value;
        return merged;
    }
}
