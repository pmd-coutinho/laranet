using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Logging;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using Xunit;
using IMiddleware = LaraNet.Core.Http.IMiddleware;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25: middleware names, groups and priority, session flash data, <c>Context</c> and the log line format, diffed
/// against Laravel 12's recorded answers (<c>conformance/m25-laravel/recorded/laravel.json</c>).
/// </summary>
[Collection(ContextCollection.Name)]
public sealed class NamesSessionContextConformanceM25Tests
{
    // ---------------------------------------------------------------------------------------------------------------
    // Middleware names, groups, priority
    // ---------------------------------------------------------------------------------------------------------------

    private sealed class Recorded(string text) : IMiddleware
    {
        public string Text => text;

        public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
    }

    private sealed class P1;
    private sealed class P2;
    private sealed class P3;
    private sealed class P4;

    private static MiddlewareAliasFactory As(string name, Type? priority = null) => parameters =>
    {
        var middleware = new Recorded(parameters.Length == 0 ? name : name + ":" + string.Join(",", parameters));
        Func<IServiceProvider, IMiddleware> factory = _ => middleware;
        return priority is null ? factory : MiddlewareFactory.Tag(factory, priority);
    };

    private static string[] Texts(IEnumerable<Func<IServiceProvider, IMiddleware>> factories)
        => factories.Select(static f => ((Recorded)f(null!)).Text).ToArray();

    [Fact]
    public void MiddlewareNamesResolveAsMiddlewareNameResolverDoes()
    {
        var section = M25Recording.Section("middleware");
        var catalog = MiddlewareCatalog.Empty();
        foreach (var (alias, type) in section["map"]!.AsObject())
            catalog.Alias(alias, As(type!.GetValue<string>()));
        // Laravel's group entries that are class names are aliases in LaraNet (no class names in strings).
        catalog.Alias("EncryptCookies", As("EncryptCookies")).Alias("StartSession", As("StartSession"));
        foreach (var (group, entries) in section["groups"]!.AsObject())
            catalog.Group(group, entries!.AsArray().Select(static e => e!.GetValue<string>()).ToArray());

        foreach (var @case in section["resolved"]!.AsArray())
        {
            var name = @case!["name"]!.GetValue<string>();
            var expected = @case["resolved"]!.AsArray().Select(static e => e!.GetValue<string>()).ToArray();
            if (name.Contains('\\', StringComparison.Ordinal))
            {
                // Documented: LaraNet never turns a string into a type (no reflection); a class is registered as an alias.
                Assert.Throws<InvalidOperationException>(() => catalog.Resolve(name));
                continue;
            }
            Assert.Equal(expected, Texts(catalog.Resolve(name)));
        }
    }

    [Fact]
    public void PrioritySortingAndDeduplicationMatchSortedMiddleware()
    {
        var section = M25Recording.Section("middleware");
        var catalog = MiddlewareCatalog.Empty()
            .SetPriority(typeof(P1), typeof(P2), typeof(P3), typeof(P4))
            .Alias("P1", As("P1", typeof(P1))).Alias("P2", As("P2", typeof(P2))).Alias("P3", As("P3", typeof(P3))).Alias("P4", As("P4", typeof(P4)))
            .Alias("X", As("X")).Alias("Y", As("Y")).Alias("Z", As("Z"))
            .Alias("A", As("A")).Alias("B", As("B")).Alias("C", As("C"));
        foreach (var @case in section["sort"]!.AsArray())
        {
            var list = @case!["middleware"]!.AsArray().Select(static e => e!.GetValue<string>()).ToArray();
            var expected = @case["sorted"]!.AsArray().Select(static e => e!.GetValue<string>()).ToArray();
            Assert.Equal(expected, Texts(catalog.Prepare([RouteMiddleware.Named(list)])));
        }

        var unique = section["unique"]!.AsArray().Select(static e => e!.GetValue<string>()).ToArray();
        Assert.Equal(unique, Texts(catalog.Prepare([RouteMiddleware.Named("A", "B", "A", "C:1", "C:1", "C:2")])));
    }

    [Fact]
    public void DefaultAliasesGroupsPriorityAndGlobalStackFollowLaravel()
    {
        var section = M25Recording.Section("middleware");
        var catalog = new MiddlewareCatalog();
        foreach (var (alias, _) in section["default_aliases"]!.AsObject())
            Assert.True(catalog.HasAlias(alias), alias);
        foreach (var (group, _) in section["default_groups"]!.AsObject())
            Assert.True(catalog.HasGroup(group), group);

        // LaraNet's priority list is Laravel's, in Laravel's order, for the middleware LaraNet has as types.
        var laravel = section["default_priority"]!.AsArray().Select(static e => e!.GetValue<string>()).ToList();
        var mine = catalog.Priority.Select(static t => t.Name switch
        {
            "IAuthenticatesRequests" => "AuthenticatesRequests",
            "IAuthenticatesSessions" => "AuthenticatesSessions",
            "IAuthorizesRequests" => "Authorize",
            var n => n,
        }).ToList();
        var positions = mine.Select(n => laravel.IndexOf(n)).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);

        // The global stack: Laravel's, without InvokeDeferredCallbacks (LaraNet has no defer()).
        using var app = Application.Configure()
            .WithRoutes(routes => routes.Map(static r => r.Get("/", static (_, _) => ValueTask.FromResult(Response.Text("ok")))))
            .Build();
        var globals = app.DescribeRoutes().Single().Middleware
            .Where(static m => m.Stage == RouteMiddlewareStage.Global).Select(static m => m.Type!.Name).ToArray();
        var expectedGlobals = section["default_global"]!.AsArray().Select(static e => e!.GetValue<string>())
            .Where(static n => n != "InvokeDeferredCallbacks").ToArray();
        Assert.Equal(expectedGlobals, globals);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Session flash data
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void SessionFlashNowReflashKeepAndValuesMatchLaravelAcrossRequests()
    {
        foreach (var (scenario, steps) in M25Recording.Section("session").AsObject())
        {
            SessionState? state = null;
            var step = 0;
            foreach (var request in steps!.AsArray())
            {
                var session = new Session(state, DateTimeOffset.UtcNow);
                AssertVisible($"{scenario} #{step} loaded", request!["loaded"]!, session);
                foreach (var op in request["ops"]!.AsArray())
                    Apply(session, op!.AsArray());
                AssertVisible($"{scenario} #{step} during", request["during"]!, session);
                state = session.ToState(DateTimeOffset.UtcNow);
                step++;
            }
        }
    }

    private static void Apply(Session session, JsonArray op)
    {
        var name = op[0]!.GetValue<string>();
        var args = op.Skip(1).ToArray();
        switch (name)
        {
            case "flash" when args[1] is JsonValue v && v.TryGetValue<string>(out var text):
                session.Flash(args[0]!.GetValue<string>(), text);
                break;
            case "flash":
                session.Flash(args[0]!.GetValue<string>(), args[1]!.DeepClone(), M25JsonContext.Default.JsonNode);
                break;
            case "now":
                session.Now(args[0]!.GetValue<string>(), args[1]!.GetValue<string>());
                break;
            case "reflash":
                session.Reflash();
                break;
            case "keep":
                session.Keep(args.Length == 0 ? [] : args[0]!.AsArray().Select(static k => k!.GetValue<string>()).ToArray());
                break;
            case "put" when args[1] is JsonValue v && v.TryGetValue<long>(out var number):
                session.Put(args[0]!.GetValue<string>(), number);
                break;
            case "put" when args[1] is JsonValue v && v.TryGetValue<string>(out var text):
                session.Put(args[0]!.GetValue<string>(), text);
                break;
            case "put":
                session.Put(args[0]!.GetValue<string>(), args[1]!.DeepClone(), M25JsonContext.Default.JsonNode);
                break;
            case "push":
                session.Push(args[0]!.GetValue<string>(), args[1]!.GetValue<string>());
                break;
            case "increment":
                session.Increment(args[0]!.GetValue<string>(), args.Length > 1 ? args[1]!.GetValue<long>() : 1);
                break;
            case "decrement":
                session.Decrement(args[0]!.GetValue<string>(), args.Length > 1 ? args[1]!.GetValue<long>() : 1);
                break;
            case "forget":
                session.Forget(args[0]!.GetValue<string>());
                break;
            case "pull":
                session.Pull(args[0]!.GetValue<string>());
                break;
            default:
                throw new InvalidOperationException("Unknown session operation " + name);
        }
    }

    private static void AssertVisible(string label, JsonNode expected, Session session)
    {
        var values = session.All().Where(static p => p.Key != "_token").ToDictionary();
        var expectedValues = expected["values"] as JsonObject ?? [];
        Assert.True(expectedValues.Select(static p => p.Key).Order().SequenceEqual(values.Keys.Order()),
            $"{label}: keys Laravel [{string.Join(",", expectedValues.Select(static p => p.Key))}], LaraNet [{string.Join(",", values.Keys)}]");
        foreach (var (key, value) in expectedValues)
        {
            var mine = values[key];
            if (value is JsonValue v && v.TryGetValue<string>(out var text))
                Assert.True(text == mine, $"{label}: {key} Laravel '{text}', LaraNet '{mine}'");
            else
                Assert.True(JsonNode.DeepEquals(value, JsonNode.Parse(mine)), $"{label}: {key} Laravel {value?.ToJsonString()}, LaraNet {mine}");
        }
        Assert.Equal(Strings(expected["new"]), session.NewFlashKeys.Order());
        Assert.Equal(Strings(expected["old"]), session.OldFlashKeys.Order());

        static IEnumerable<string> Strings(JsonNode? node) => node!.AsArray().Select(static k => k!.GetValue<string>()).Order();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Context
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ContextOperationsScopesAndPayloadMatchLaravel()
    {
        var recorded = M25Recording.Section("context");
        var context = new ContextRepository();
        context.Add("trace", "abc");
        context.Add([KeyValuePair.Create<string, object?>("user", 7), KeyValuePair.Create<string, object?>("role", "admin")]);
        context.AddHidden("secret", "s3cr3t");
        context.AddIf("trace", "ignored");
        context.Push("breadcrumbs", "first", "second");
        context.Push("breadcrumbs", "third");
        var popped = context.Pop("breadcrumbs");
        context.Increment("hits");
        context.Increment("hits", 4);
        context.Decrement("hits");
        context.When(true, static c => c.Add("when_true", 1), static c => c.Add("when_false", 1));
        context.When(false, static c => c.Add("when_true2", 1), static c => c.Add("when_false2", 1));
        var remembered = context.Remember("remembered", static () => "first");
        var rememberedAgain = context.Remember("remembered", static () => "second");

        var state = recorded["state"]!;
        AssertJson(state["all"], context.All());
        AssertJson(state["hidden"], context.AllHidden());
        Assert.Equal(state["popped"]!.GetValue<string>(), popped);
        Assert.Equal(state["remembered"]!.AsArray().Select(static r => r!.GetValue<string>()), new[] { remembered, rememberedAgain });
        Assert.Equal(state["stack_contains"]!.AsArray().Select(static r => r!.GetValue<bool>()),
            new[] { context.StackContains("breadcrumbs", "first"), context.StackContains("breadcrumbs", "third") });
        var push = Assert.Throws<InvalidOperationException>(() => context.Push("trace", "x"));
        Assert.Equal(state["push_error"]!["message"]!.GetValue<string>(), push.Message);
        // Documented: Laravel's pop on a missing key is PHP's "Undefined array key" warning turned ErrorException.
        Assert.False(state["pop_error"]!["ok"]!.GetValue<bool>());
        Assert.Throws<InvalidOperationException>(() => context.Pop("missing"));

        var inside = context.Scope(() => context.All().ToDictionary(),
            [KeyValuePair.Create<string, object?>("scoped", "yes")], [KeyValuePair.Create<string, object?>("hidden_scoped", "h")]);
        AssertJson(recorded["scope"]!["inside"], inside);
        AssertJson(recorded["scope"]!["after"], context.All());

        // A job payload carries data and hidden, and a job restores both.
        var payload = JsonNode.Parse(context.Dehydrate()!)!;
        Assert.True(recorded["payload"]!["key_present"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(recorded["payload"]!["data"], payload["data"]), payload.ToJsonString());
        Assert.True(JsonNode.DeepEquals(recorded["payload"]!["hidden"], payload["hidden"]), payload.ToJsonString());
        var hydrated = new ContextRepository().Hydrate(context.Dehydrate());
        AssertJson(recorded["hydrated"]!["all"], hydrated.All());
        AssertJson(recorded["hydrated"]!["hidden"], hydrated.AllHidden());
        Assert.Equal(recorded["empty_payload_has_key"]!.GetValue<bool>(), new ContextRepository().Dehydrate() is not null);
    }

    [Fact]
    public void LogRecordsCarryContextAsExtraAndNeverHiddenContext()
    {
        var records = new List<LogRecord>();
        using var manager = new LogManager(environment: "production");
        manager.Extend("recorder", _ => [new CapturingHandler(records)]);
        using var scope = Context.BeginScope();
        var channel = manager.Build(new Dictionary<string, object?> { ["driver"] = "recorder", ["name"] = "production" });
        Context.Add("request_id", "r-1");
        Context.AddHidden("token", "never-logged");
        channel.Info("Hello {name}", new Dictionary<string, object?> { ["name"] = "Ada" });
        channel.WithContext(new Dictionary<string, object?> { ["channel_ctx"] = 1 });
        channel.Warning("Second", new Dictionary<string, object?> { ["call"] = true });

        var expected = M25Recording.Section("context")["log_records"]!.AsArray();
        Assert.Equal(expected.Count, records.Count);
        for (var i = 0; i < records.Count; i++)
        {
            Assert.Equal(expected[i]!["level"]!.GetValue<string>(), LogSeverities.Name(records[i].Level));
            Assert.Equal(expected[i]!["message"]!.GetValue<string>(), records[i].Message);
            AssertJson(expected[i]!["context"], records[i].Context);
            AssertJson(expected[i]!["extra"], records[i].Extra);
            Assert.DoesNotContain("never-logged", LineFormatter.Format(records[i]), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LineFormatterAndPlaceholdersMatchMonolog()
    {
        var section = M25Recording.Section("log_format");
        var when = new DateTimeOffset(2026, 12, 18, 10, 11, 12, TimeSpan.Zero);
        foreach (var line in section["lines"]!.AsArray())
        {
            var record = new LogRecord(when, line!["channel"]!.GetValue<string>(), LogSeverities.Parse(line["level"]!.GetValue<string>()),
                line["message"]!.GetValue<string>(), Map(line["context"]), Map(line["extra"]));
            Assert.Equal(line["line"]!.GetValue<string>(), LineFormatter.Format(record));
        }
        foreach (var placeholder in section["placeholders"]!.AsArray())
        {
            Assert.Equal(placeholder!["result"]!.GetValue<string>(),
                LineFormatter.ReplacePlaceholders(placeholder["message"]!.GetValue<string>(), Map(placeholder["context"])));
        }
    }

    internal static IReadOnlyDictionary<string, object?> Map(JsonNode? node)
        => node is JsonObject o
            ? o.ToDictionary(static p => p.Key, static p => ContextValue.Read(JsonSerializer.SerializeToElement(p.Value, M25JsonContext.Default.JsonNode), 0))
            : new Dictionary<string, object?>();

    internal static void AssertJson(JsonNode? expected, IReadOnlyDictionary<string, object?> actual)
    {
        var json = JsonNode.Parse(LineFormatter.Json(actual));
        var normalized = expected is JsonArray { Count: 0 } ? new JsonObject() : expected;
        Assert.True(JsonNode.DeepEquals(normalized, json), $"Laravel {expected?.ToJsonString()}, LaraNet {json?.ToJsonString()}");
    }

    private sealed class CapturingHandler(List<LogRecord> records) : ILogHandler
    {
        public LogSeverity Level => LogSeverity.Debug;

        public void Write(LogRecord record) => records.Add(record);
    }
}

/// <summary>Tests that touch the process-wide <c>Context</c> callbacks or <c>LogManager.Current</c> run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ContextCollection
{
    public const string Name = "M25 Context";
}
