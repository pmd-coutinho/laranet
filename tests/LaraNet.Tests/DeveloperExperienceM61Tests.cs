using System.Collections.Concurrent;
using System.Collections.Immutable;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using LaraNet.Generators;
using DefaultHttpContext = Microsoft.AspNetCore.Http.DefaultHttpContext;
using IMiddleware = LaraNet.Core.Http.IMiddleware;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

// ---- An owner-only document API in the test assembly, built with [CurrentUser], [Can<T>] and no registrations
// ---- for its binder or policy: GeneratedRouteRegistry.RegisterControllers adds both by convention.

public sealed class M61User(int id)
{
    public int Id { get; } = id;
}

public sealed class M61OtherUser;

public sealed class M61Doc(int id, int ownerId, bool locked = false)
{
    public int Id { get; } = id;
    public int OwnerId { get; } = ownerId;
    public bool Locked { get; } = locked;
}

public sealed class M61Docs
{
    public readonly ConcurrentDictionary<int, M61Doc> Items = new()
    {
        [1] = new M61Doc(1, ownerId: 7),
        [2] = new M61Doc(2, ownerId: 8),
        [3] = new M61Doc(3, ownerId: 7, locked: true),
    };
    public int Lookups;
    public int Writes;
}

public sealed class M61DocBinder(M61Docs docs) : IRouteModelBinder<M61Doc, int>
{
    public ValueTask<M61Doc?> BindAsync(int key, CancellationToken ct = default)
    {
        Interlocked.Increment(ref docs.Lookups);
        return ValueTask.FromResult(docs.Items.GetValueOrDefault(key));
    }
}

public sealed class M61DocPolicy : IResourcePolicy<M61User, M61Doc>
{
    public const string NotOwner = "Only the owner can update this document.";
    public const string Locked = "This document is locked.";

    public PolicyResult Authorize(M61User user, M61Doc doc, string ability)
    {
        if (ability != "update")
            return PolicyResult.Deny("Unknown ability.");
        if (doc.OwnerId != user.Id)
            return PolicyResult.Deny(NotOwner);
        return doc.Locked ? PolicyResult.Conflict(Locked) : PolicyResult.Allow();
    }
}

// Title is non-nullable, the type the action receives after validation; JSON can still leave it null.
public sealed record M61Form(string Title) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
        => string.IsNullOrWhiteSpace(Title) ? new() { ["title"] = ["The title field is required."] } : null;
}

/// <summary>
/// Authenticates "X-User: 7" as user 7. "challenge" returns the application's 401 (request.Unauthenticated());
/// any other value is a 401 of its own.
/// </summary>
public sealed class M61Authenticate : IMiddleware
{
    public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        var header = request.Header("X-User");
        if (header == "other")
            request.SetUser(new M61OtherUser());
        else if (int.TryParse(header, out var id))
            request.SetUser(new M61User(id));
        else if (header == "challenge")
            return ValueTask.FromResult(request.Unauthenticated());
        else if (header is not null)
            return ValueTask.FromResult(Response.Error("Bad token.", 401));
        return next(request);
    }
}

public sealed class M61DocsController
{
    // The M6 issue tracker's update: authentication, body (422), model (404), policy (403/409), action.
    [Put("/m61/docs/{doc:int}")]
    [Middleware<M61Authenticate>]
    [Can<M61User>("update", nameof(doc))]
    public Response Update([FromBody] M61Form form, M61Doc doc, M61Docs docs)
    {
        Interlocked.Increment(ref docs.Writes);
        return Response.Text($"updated {doc.Id}: {form.Title}");
    }

    // The middleware sets a user only when X-User is sent, and the store comes before the user:
    // an anonymous request still gets 401 before the body is read or the store is constructed.
    [Post("/m61/docs")]
    [Middleware<M61Authenticate>]
    public Response Store(M61Docs docs, [FromBody] M61Form form, [CurrentUser] M61User user)
    {
        Interlocked.Increment(ref docs.Writes);
        return Response.Text($"created by {user.Id}: {form.Title}", statusCode: 201);
    }

    [Get("/m61/me")]
    [Middleware<M61Authenticate>]
    public Response Me([CurrentUser] M61User? user) => Response.Text(user is null ? "anonymous" : $"user {user.Id}");
}

public sealed class DeveloperExperienceM61Tests
{
    private static Application BuildApp(Action<IServiceCollection>? configure = null) => Application.Configure()
        .WithServices(s =>
        {
            GeneratedRouteRegistry.RegisterControllers(s);
            s.AddSingleton<M61Docs>();
            configure?.Invoke(s);
        })
        .WithRoutes(r => r.Map(router =>
        {
            router.Put("/m61/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update);
            router.Post("/m61/docs", GeneratedDispatchers.M61DocsController_Store);
            router.Get("/m61/me", GeneratedDispatchers.M61DocsController_Me);
        }))
        .Build();

    private static Request Json(string method, string path, string? body, string? user)
    {
        var headers = new Dictionary<string, string>();
        if (user is not null)
            headers["X-User"] = user;
        return Request.Create(method, path, body, headers);
    }

    private static async Task<(int Status, string Body)> Send(Application app, Request request)
    {
        var response = await app.Kernel.HandleAsync(request, CancellationToken.None);
        var context = new DefaultHttpContext();
        var stream = new MemoryStream();
        context.Response.Body = stream;
        await response.WriteToAsync(context.Response, CancellationToken.None);
        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task DeclaredPolicyKeepsTheIssueTrackerContractOrder()
    {
        await using var app = BuildApp();
        var docs = app.Services.GetRequiredService<M61Docs>();

        // Each row: user, path, body -> status, body. Order of checks: auth, body, model, policy.
        (string? User, string Path, string? Body, int Status, string Expected)[] cases =
        [
            ("bad", "/m61/docs/1", """{"title":"x"}""", 401, """{"error":"Bad token."}"""),
            ("8", "/m61/docs/1", """{"title":""}""", 422, """{"errors":{"title":["The title field is required."]}}"""),
            ("8", "/m61/docs/1", "{", 400, """{"error":"Invalid JSON request payload."}"""),
            ("8", "/m61/docs/99", """{"title":"x"}""", 404, "Not Found"),
            ("8", "/m61/docs/1", """{"title":"x"}""", 403, $$"""{"error":"{{M61DocPolicy.NotOwner}}"}"""),
            ("7", "/m61/docs/3", """{"title":"x"}""", 409, $$"""{"error":"{{M61DocPolicy.Locked}}"}"""),
            ("7", "/m61/docs/1", """{"title":"x"}""", 200, "updated 1: x"),
        ];

        foreach (var c in cases)
        {
            var (status, body) = await Send(app, Json("PUT", c.Path, c.Body, c.User));
            Assert.True(c.Status == status, $"{c.User} {c.Path} {c.Body}: expected {c.Status}, got {status} {body}");
            Assert.Equal(c.Expected, body);
        }

        // Only the owner's request wrote. 422 and 400 never looked the document up.
        Assert.Equal(1, docs.Writes);
        Assert.Equal(4, docs.Lookups);
    }

    [Fact]
    public async Task AnonymousRequestIsRejectedBeforeTheBodyOrServices()
    {
        // This app's own count (other test classes construct M61Docs too): the later registration wins.
        var constructed = 0;
        await using var app = BuildApp(s => s.AddSingleton(_ =>
        {
            Interlocked.Increment(ref constructed);
            return new M61Docs();
        }));

        var anonymous = await Send(app, Json("POST", "/m61/docs", "{", user: null));
        // Malformed JSON would be a 400: the body was not read. The singleton store was not constructed.
        Assert.Equal((401, """{"error":"Authentication required."}"""), anonymous);
        Assert.Equal(0, Volatile.Read(ref constructed));

        var asUser = await Send(app, Json("POST", "/m61/docs", """{"title":"t"}""", "5"));
        Assert.Equal((201, "created by 5: t"), asUser);
        Assert.Equal(1, Volatile.Read(ref constructed));
    }

    // What the generator emits on a dispatcher that needs a user and has no [Middleware<T>] of its own
    // (asserted in ActionWithItsOwnMiddlewareIsNotMarkedForTheStartupUserCheck and CurrentUserIsCheckedFirstAndThePolicyLast).
    [RequiresAuthenticatedUser("M61DocsController.Unguarded")]
    private static ValueTask<Response> UnguardedDispatcher(IServiceProvider services, Request request)
        => ValueTask.FromResult(Response.Text("never"));

    [Fact]
    public void RouteThatNeedsAUserButRunsNoMiddlewareFailsAtStartup()
    {
        // M6.1 round 3: removing the authentication middleware built and started cleanly, then answered every
        // request, even one with a valid token, with 401.
        var ex = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithRoutes(r => r.Map(router => router.Post("/m61/unguarded", UnguardedDispatcher)))
            .Build());

        Assert.Contains("Some routes need an authenticated user ([CurrentUser] or [Can]) but no middleware runs before them", ex.Message);
        Assert.Contains("  POST /m61/unguarded (M61DocsController.Unguarded)", ex.Message);
        Assert.Contains("Add [Middleware<YourAuthentication>] to the action or controller", ex.Message);

        // Group or global middleware may authenticate, so either satisfies the check.
        using var inGroup = Application.Configure()
            .WithServices(s => s.AddScoped<M61Authenticate>())
            .WithRoutes(r => r.Map(router => router.Middleware<M61Authenticate>().Group(g => g.Post("/m61/unguarded", UnguardedDispatcher))))
            .Build();
        using var withGlobal = Application.Configure()
            .WithMiddleware(m => m.Use<M61Authenticate>())
            .WithRoutes(r => r.Map(router => router.Post("/m61/unguarded", UnguardedDispatcher)))
            .Build();
    }

    private static Request WithUser(Request request, object user)
    {
        request.SetItem(AuthRequestExtensions.UserItemKey, user);
        return request;
    }

    [Fact]
    public async Task NullableCurrentUserReceivesNullForAnonymousRequests()
    {
        await using var app = BuildApp();

        Assert.Equal((200, "anonymous"), await Send(app, Json("GET", "/m61/me", null, null)));
        Assert.Equal((200, "user 7"), await Send(app, Json("GET", "/m61/me", null, "7")));
    }

    [Fact]
    public async Task AUserOfTheWrongTypeIsAServerErrorThatNamesBothTypes()
    {
        await using var app = BuildApp();

        var (status, _) = await Send(app, Json("GET", "/m61/me", null, "other"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RouteAuthorization.FindUser<M61User>(WithUser(Request.Create("GET", "/"), new M61OtherUser()), "M61DocsController.Me"));

        Assert.Equal(500, status);
        Assert.Equal(
            "M61DocsController.Me asks for the current user as M61User, but the request's user is a M61OtherUser. " +
            "Change the [CurrentUser] parameter or the TUser of [Can<TUser>] to M61OtherUser, " +
            "or pass the expected type to request.SetUser in the authentication middleware.",
            ex.Message);
    }

    [Fact]
    public async Task ApplicationsCanReplaceTheAuthorizationResponses()
    {
        await using var app = BuildApp(s => s.AddSingleton<IAuthorizationResponses, BearerResponses>());

        var anonymous = await app.Kernel.HandleAsync(Json("POST", "/m61/docs", """{"title":"t"}""", null), CancellationToken.None);
        var denied = await Send(app, Json("PUT", "/m61/docs/1", """{"title":"x"}""", "8"));

        Assert.Equal(401, anonymous.StatusCode);
        Assert.Equal("Bearer", anonymous.GetHeader("WWW-Authenticate"));
        Assert.Equal((403, $"denied: {M61DocPolicy.NotOwner}"), denied);
    }

    [Fact]
    public async Task MiddlewareAndDispatcherShareOneUnauthenticatedResponse()
    {
        await using var plain = BuildApp();
        var plainDispatcher = await plain.Kernel.HandleAsync(Json("POST", "/m61/docs", """{"title":"t"}""", null), CancellationToken.None);
        var plainMiddleware = await plain.Kernel.HandleAsync(Json("POST", "/m61/docs", """{"title":"t"}""", "challenge"), CancellationToken.None);
        Assert.Same(DefaultAuthorizationResponses.Instance.Unauthenticated(null!), plainDispatcher);
        Assert.Same(plainDispatcher, plainMiddleware);
        Assert.Null(plainMiddleware.GetHeader("WWW-Authenticate"));

        await using var bearer = BuildApp(s => s.AddAuthenticationChallenge("Bearer"));
        var dispatcher = await bearer.Kernel.HandleAsync(Json("POST", "/m61/docs", """{"title":"t"}""", null), CancellationToken.None);
        var middleware = await bearer.Kernel.HandleAsync(Json("POST", "/m61/docs", """{"title":"t"}""", "challenge"), CancellationToken.None);
        Assert.Same(dispatcher, middleware);
        Assert.Equal(401, middleware.StatusCode);
        Assert.Equal("Bearer", middleware.GetHeader("WWW-Authenticate"));
        Assert.Equal((401, """{"error":"Authentication required."}"""), await Send(bearer, Json("POST", "/m61/docs", "{}", "challenge")));
        // Denials keep the defaults.
        Assert.Equal((403, $$"""{"error":"{{M61DocPolicy.NotOwner}}"}"""), await Send(bearer, Json("PUT", "/m61/docs/1", """{"title":"x"}""", "8")));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddAuthenticationChallenge(" "));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"title":null}""")]
    public async Task NonNullableFormFieldThatIsMissingIsAValidationErrorNotABadRequest(string body)
    {
        await using var app = BuildApp();
        Assert.Equal((422, """{"errors":{"title":["The title field is required."]}}"""), await Send(app, Json("POST", "/m61/docs", body, "5")));
    }

    private sealed class BearerResponses : IAuthorizationResponses
    {
        private static readonly Response Challenge = Response.Error("Authentication required.", 401)
            .WithHeader("WWW-Authenticate", "Bearer").Freeze();

        public Response Unauthenticated(Request request) => Challenge;
        public Response Denied(Request request, PolicyResult decision) => Response.Text($"denied: {decision.Reason}", decision.StatusCode);
    }

    [Fact]
    public void DefaultDenialsAreCachedPerStatusAndReason()
    {
        var request = Request.Create("GET", "/");
        var first = DefaultAuthorizationResponses.Instance.Denied(request, PolicyResult.Deny("m61 cached"));
        var second = DefaultAuthorizationResponses.Instance.Denied(request, PolicyResult.Deny("m61 cached"));
        var conflict = DefaultAuthorizationResponses.Instance.Denied(request, PolicyResult.Deny("m61 cached", 409));

        Assert.Same(first, second);
        // A denial never looks like success, even when a policy returns a non-error status.
        Assert.Equal(403, DefaultAuthorizationResponses.Instance.Denied(request, default).StatusCode);
        Assert.Equal(403, DefaultAuthorizationResponses.Instance.Denied(request, new PolicyResult(false, 200, "m61 nope")).StatusCode);
        Assert.NotSame(first, conflict);
        Assert.Equal(409, conflict.StatusCode);
        // Frozen: a middleware header on one request returns a copy and leaves the cached response alone.
        Assert.NotSame(first, first.WithHeader("X-Trace", "1"));
        Assert.Null(first.GetHeader("X-Trace"));
    }

    [Fact]
    public void MissingPolicyFailsAtStartupWithAFixIt()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Application.Configure()
            .WithServices(s =>
            {
                s.AddScoped<M61DocsController>();
                s.AddScoped<M61Authenticate>();
                s.AddSingleton<M61Docs>();
                s.AddRouteModelBinder<M61Doc, int, M61DocBinder>();
            })
            .WithRoutes(r => r.Map(router => router.Put("/m61/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update)))
            .Build());

        Assert.Contains(
            "PUT /m61/docs/{doc:int} (M61DocsController.Update): [Can<M61User>] on 'doc' needs a policy: IResourcePolicy<M61User, M61Doc> is not registered (the policy must implement exactly this interface). " +
            "Call services.AddPolicy<M61User, M61Doc, YourPolicy>(), or add a class that implements it " +
            "to this project (GeneratedRouteRegistry.RegisterControllers registers it unless it is marked [RegisterExplicitly]).",
            ex.Message);
    }

    [Fact]
    public async Task ExplicitRegistrationsOverrideTheConvention()
    {
        // Registered before RegisterControllers: TryAdd keeps it.
        await using var before = Application.Configure()
            .WithServices(s =>
            {
                s.AddSingleton<IResourcePolicy<M61User, M61Doc>, AllowAll>();
                GeneratedRouteRegistry.RegisterControllers(s);
                s.AddSingleton<M61Docs>();
            })
            .WithRoutes(r => r.Map(router => router.Put("/m61/docs/{doc:int}", GeneratedDispatchers.M61DocsController_Update)))
            .Build();
        // Registered after: the container resolves the last registration.
        await using var after = BuildApp(s => s.AddSingleton<IResourcePolicy<M61User, M61Doc>, AllowAll>());

        Assert.Equal(200, (await Send(before, Json("PUT", "/m61/docs/1", """{"title":"x"}""", "8"))).Status);
        Assert.Equal(200, (await Send(after, Json("PUT", "/m61/docs/1", """{"title":"x"}""", "8"))).Status);
        Assert.IsType<M61DocBinder>(after.Services.CreateScope().ServiceProvider.GetRequiredService<IRouteModelBinder<M61Doc, int>>());
    }

    private sealed class AllowAll : IResourcePolicy<M61User, M61Doc>
    {
        public PolicyResult Authorize(M61User user, M61Doc resource, string ability) => PolicyResult.Allow();
    }

    // ---- Generator output and diagnostics ----

    private const string Prelude = """
        using System.Threading;
        using System.Threading.Tasks;
        using LaraNet.Core.Auth;
        using LaraNet.Core.Http;
        using LaraNet.Core.Routing;
        public sealed class User { public int Id { get; set; } }
        public sealed class Issue { public int OwnerId { get; set; } }
        public interface IIssues { }
        public sealed class IssueBinder : IRouteModelBinder<Issue, int>
        {
            public ValueTask<Issue?> BindAsync(int key, CancellationToken ct = default) => default;
        }
        public sealed class IssuePolicy : IResourcePolicy<User, Issue>
        {
            public PolicyResult Authorize(User user, Issue issue, string ability) => PolicyResult.Allow();
        }
        public sealed record IssueForm(string? Title) : IFormRequest
        {
            public System.Collections.Generic.Dictionary<string, string[]>? Validate() => null;
        }
        """;

    [Fact]
    public void CurrentUserIsCheckedFirstAndThePolicyLast()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Put("/issues/{issue:int}")]
                [Can<User>("update", nameof(issue))]
                public Response Update(IIssues issues, [FromBody] IssueForm form, Issue issue, [CurrentUser] User user) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("if (!global::LaraNet.Core.Auth.RouteAuthorization.TryGetUser<global::User>(request, \"IssueController.Update\", out var user0)) return global::LaraNet.Core.Auth.RouteAuthorization.Unauthenticated(services, request);", source);
        var order = new[]
        {
            "RouteAuthorization.TryGetUser<global::User>",
            "GetRequiredService<global::IIssues>()",
            "FormRequest.CheckContentType(request)",
            "RouteBinding.BindAsync<global::Issue, int>(",
            // M24: the policy runs through the gate's one authorization path (before and after hooks when a gate is registered).
            "var authz0 = global::LaraNet.Core.Auth.RouteAuthorization.Authorize(services, services.GetRequiredService<global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Issue>>(), user0, p2, \"update\");",
            "if (!authz0.IsAllowed) return global::LaraNet.Core.Auth.RouteAuthorization.Denied(services, request, authz0);",
            "controller.Update(p0, p1, p2, user0)",
        }.Select(s => source.IndexOf(s, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.OrderBy(static i => i), order);
        Assert.Contains("[global::LaraNet.Core.Routing.RequiresService(typeof(global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Issue>), \"[Can] issue\", \"IssueController.Update\")]", source);
        Assert.Contains("[global::LaraNet.Core.Auth.RequiresAuthenticatedUser(\"IssueController.Update\")]", source);
    }

    [Fact]
    public void SyncDispatchersWrapTheAuthorizationResponses()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/me")]
                public Response Me([CurrentUser] User user) => Response.Text("ok");

                [Get("/maybe")]
                public Response Maybe([CurrentUser] User? user) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("out var user0)) return new ValueTask<Response>(global::LaraNet.Core.Auth.RouteAuthorization.Unauthenticated(services, request));", source);
        Assert.Contains("var user0 = global::LaraNet.Core.Auth.RouteAuthorization.FindUser<global::User>(request, \"IssueController.Maybe\");", source);
    }

    [Fact]
    public void CurrentUserOfAValueTypeIsRejected()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class IssueController
            {
                [Get("/me")]
                public Response Me([CurrentUser] int userId) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN009", error.Id);
        Assert.Equal("userId", error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan));
    }

    [Fact]
    public void PolicyOnAnUnknownParameterIsABuildErrorOnTheAttribute()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class IssueController
            {
                [Put("/issues/{issue:int}")]
                [Can<User>("update", "issueModel")]
                public Response Update(Issue issue) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN010", error.Id);
        Assert.Equal(
            "[Can] on 'IssueController.Update' authorizes 'issueModel', but the action has no parameter with that name (parameters: issue). " +
            "Use nameof(parameter) so a rename keeps them in step.",
            error.GetMessage());
        Assert.StartsWith("Can<User>(", error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan));
        Assert.DoesNotContain("IssueController_Update", source);
    }

    [Theory]
    [InlineData("Issue? issue", "is nullable (Issue?), so the policy could receive null")]
    [InlineData("Request issue", "is the Request")]
    [InlineData("[CurrentUser] User issue", "is the current user")]
    public void PolicyOnAParameterThatCannotBeAuthorizedIsRejected(string parameter, string reason)
    {
        var (diagnostics, _) = RunGenerator($$"""
            public sealed class IssueController
            {
                [Put("/issues/{id:int}")]
                [Can<User>("update", "issue")]
                public Response Update(int id, {{parameter}}) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN011", error.Id);
        Assert.Contains($"authorizes 'issue', which {reason}", error.GetMessage());
    }

    [Fact]
    public void BindersAndPoliciesAreRegisteredByConvention()
    {
        var (diagnostics, source) = RunGenerator("""
            public abstract class BaseBinder : IRouteModelBinder<User, int>
            {
                public ValueTask<User?> BindAsync(int key, CancellationToken ct = default) => default;
            }
            public sealed class GenericPolicy<T> : IResourcePolicy<User, T>
            {
                public PolicyResult Authorize(User user, T resource, string ability) => PolicyResult.Allow();
            }
            public sealed class NoPublicConstructorPolicy : IResourcePolicy<User, string>
            {
                private NoPublicConstructorPolicy() { }
                public PolicyResult Authorize(User user, string resource, string ability) => PolicyResult.Allow();
            }
            public static class Holder
            {
                private sealed class HiddenPolicy : IResourcePolicy<User, IIssues>
                {
                    public PolicyResult Authorize(User user, IIssues resource, string ability) => PolicyResult.Allow();
                }
            }
            public sealed class IssueController { [Get("/issues")] public Response Index() => Response.Text("ok"); }
            """);

        Assert.Empty(diagnostics);
        Assert.Contains("TryAddTransient<global::LaraNet.Core.Routing.IRouteModelBinder<global::Issue, int>, global::IssueBinder>(services);", source);
        Assert.Contains("TryAddTransient<global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Issue>, global::IssuePolicy>(services);", source);
        Assert.Equal(2, source.Split("TryAdd").Length - 1);
    }

    [Fact]
    public void TwoImplementationsOfANeededServiceAreAWarningAndNeitherIsRegistered()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class ArchivedIssueBinder : IRouteModelBinder<Issue, int>
            {
                public ValueTask<Issue?> BindAsync(int key, CancellationToken ct = default) => default;
            }
            public sealed class IssueController
            {
                [Get("/issues/{issue:int}")]
                public Response Show(Issue issue) => Response.Text("ok");
            }
            """);

        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Equal("LN012", d.Id));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Contains(
            "'LaraNet.Core.Routing.IRouteModelBinder<Issue, int>' is implemented by IssueBinder and ArchivedIssueBinder, so GeneratedRouteRegistry.RegisterControllers registers none of them. " +
            "Mark all but one [RegisterExplicitly] so the convention registers the remaining one, or register one yourself, for example services.AddTransient<LaraNet.Core.Routing.IRouteModelBinder<Issue, int>, ArchivedIssueBinder>().",
            diagnostics.Select(static d => d.GetMessage()));
        Assert.DoesNotContain("IRouteModelBinder<global::Issue, int>, global::IssueBinder>(services)", source);
        // The policy is still registered: only the ambiguous service is skipped.
        Assert.Contains("TryAddTransient<global::LaraNet.Core.Auth.IResourcePolicy<global::User, global::Issue>, global::IssuePolicy>(services);", source);
    }

    [Fact]
    public void TwoImplementationsOfAnUnusedServiceAreSilent()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class OtherIssueBinder : IRouteModelBinder<Issue, int>
            {
                public ValueTask<Issue?> BindAsync(int key, CancellationToken ct = default) => default;
            }
            public sealed class IssueController { [Get("/issues")] public Response Index() => Response.Text("ok"); }
            """);

        Assert.Empty(diagnostics);
    }

    // ---- Adversarial review fixes ----

    [Theory]
    [InlineData("[Can<User>(Abilities.Update, nameof(issue))]", "ability")]
    [InlineData("[Can<User>(null!, nameof(issue))]", "ability")]
    [InlineData("[Can<User>(\"update\", null!)]", "resource")]
    public void NullAbilityOrResourceIsABuildErrorNotASkippedCheck(string attribute, string which)
    {
        // Review finding 1: a null constant used to drop the [Can] silently, so the route ran anonymously.
        var (diagnostics, source) = RunGenerator($$"""
            public static class Abilities { public const string Update = null!; }
            public sealed class IssueController
            {
                [Put("/issues/{issue:int}")]
                {{attribute}}
                public Response Update(Issue issue) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN013", error.Id);
        Assert.Contains($"[Can] on 'IssueController.Update' has a null {which}.", error.GetMessage());
        Assert.DoesNotContain("IssueController_Update", source);
    }

    [Theory]
    [InlineData("[CurrentUser] Request request", "It is the LaraNet.Core.Http.Request, which is bound already")]
    [InlineData("[CurrentUser] CancellationToken ct", "It is the System.Threading.CancellationToken, which is bound already")]
    [InlineData("[CurrentUser, FromBody] User user", "It is also [FromBody]")]
    public void CurrentUserOnAParameterWithAnotherSourceIsRejected(string parameter, string reason)
    {
        var (diagnostics, _) = RunGenerator($$"""
            public sealed class IssueController
            {
                [Post("/issues")]
                public Response Store({{parameter}}) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics);
        Assert.Equal("LN009", error.Id);
        Assert.Contains(reason, error.GetMessage());
    }

    [Fact]
    public void NullableScalarResourceMessageDoesNotMentionRouteModels()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class IssueController
            {
                [Put("/issues/{id:int}")]
                [Can<User>("update", nameof(id))]
                public Response Update(int? id) => Response.Text("ok");
            }
            """);

        var error = Assert.Single(diagnostics, static d => d.Id == "LN011");
        Assert.EndsWith("is nullable (int?), so the policy could receive null. Make it non-nullable. Authorize a non-nullable parameter: a route model or value, the body or a service.", error.GetMessage());
    }

    [Fact]
    public void RenamingTheResourceReportsTheRouteMismatchInTheSameBuild()
    {
        // M6.1 round 3: LN010 hid LN005, so one rename took two builds to fix.
        var (diagnostics, _) = RunGenerator("""
            public sealed class IssueController
            {
                [Put("/issues/{issue:int}")]
                [Can<User>("update", "issue")]
                public Response Update(Issue item) => Response.Text("ok");
            }
            """);

        Assert.Equal(["LN005", "LN010"], diagnostics.Select(static d => d.Id).Order().ToArray());
    }

    [Fact]
    public void ConventionSkipsFileLocalContainersAndRegisterExplicitlyAndAcceptsProtectedInternal()
    {
        var (diagnostics, source) = RunGenerator("""
            file sealed class FileHolder
            {
                public sealed class NestedPolicy : IResourcePolicy<User, IIssues>
                {
                    public PolicyResult Authorize(User user, IIssues resource, string ability) => PolicyResult.Allow();
                }
            }
            public class Outer
            {
                protected internal sealed class OuterPolicy : IResourcePolicy<User, string>
                {
                    public PolicyResult Authorize(User user, string resource, string ability) => PolicyResult.Allow();
                }
            }
            [LaraNet.Core.DependencyInjection.RegisterExplicitly]
            public sealed class ArchivedIssueBinder : IRouteModelBinder<Issue, int>
            {
                public ValueTask<Issue?> BindAsync(int key, CancellationToken ct = default) => default;
            }
            public sealed class IssueController
            {
                [Get("/issues/{issue:int}")]
                public Response Show(Issue issue) => Response.Text("ok");
            }
            """);

        // ArchivedIssueBinder opted out, so IssueBinder is the only candidate: no LN012, and it is registered.
        Assert.Empty(diagnostics);
        Assert.DoesNotContain("FileHolder", source);
        Assert.DoesNotContain("ArchivedIssueBinder", source);
        Assert.Contains("TryAddTransient<global::LaraNet.Core.Routing.IRouteModelBinder<global::Issue, int>, global::IssueBinder>(services);", source);
        Assert.Contains("TryAddTransient<global::LaraNet.Core.Auth.IResourcePolicy<global::User, string>, global::Outer.OuterPolicy>(services);", source);
    }

    [Fact]
    public void AnInjectedPolicyCountsAsNeededForTheAmbiguityWarning()
    {
        var (diagnostics, _) = RunGenerator("""
            public sealed class StrictIssuePolicy : IResourcePolicy<User, Issue>
            {
                public PolicyResult Authorize(User user, Issue issue, string ability) => PolicyResult.Deny();
            }
            public sealed class IssueController
            {
                [Get("/issues/{issue:int}")]
                public Response Show(Issue issue, IResourcePolicy<User, Issue> policy) => Response.Text("ok");
            }
            """);

        Assert.Equal(2, diagnostics.Count(static d => d.Id == "LN012"));
    }

    [Fact]
    public void ActionWithItsOwnMiddlewareIsNotMarkedForTheStartupUserCheck()
    {
        var (diagnostics, source) = RunGenerator("""
            public sealed class Auth : IMiddleware
            {
                public ValueTask<Response> HandleAsync(Request request, NextMiddleware next) => next(request);
            }
            public sealed class IssueController
            {
                [Post("/issues")]
                [Middleware<Auth>]
                public Response Store([CurrentUser] User user) => Response.Text("ok");

                [Get("/maybe")]
                public Response Maybe([CurrentUser] User? user) => Response.Text("ok");
            }
            """);

        Assert.Empty(diagnostics);
        Assert.DoesNotContain("RequiresAuthenticatedUser", source);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string Source) RunGenerator(string code)
    {
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => TestMetadataReferences.FromFile(a.Location))
            .Append(TestMetadataReferences.FromFile(typeof(Response).Assembly.Location));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            "M61Diagnostics",
            [CSharpSyntaxTree.ParseText(Prelude + code, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create([new RouteDispatcherGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var source = string.Concat(driver.GetRunResult().GeneratedTrees.Select(static t => t.ToString()));

        // The generated code must compile whenever the generator reports no errors.
        if (!diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error))
        {
            var compileErrors = output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(compileErrors.Count == 0, string.Join(Environment.NewLine, compileErrors));
        }

        return (diagnostics, source);
    }
}
