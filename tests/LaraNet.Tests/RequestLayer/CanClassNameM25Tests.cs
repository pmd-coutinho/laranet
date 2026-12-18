using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Routing;
using LaraNet.Tests.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer
{

/// <summary>
/// M25 round 3: <c>can:create,Namespace\Type</c>, Laravel's <c>Authorize::getModel</c> class-name parameter. A parameter
/// with a backslash names a model class; the gate decides the ability for the class (a policy's <c>create</c>,
/// <c>viewAny</c>), the name is resolved once at startup against the registered policies, and an unknown name is a
/// startup error, not a 403 on every request.
/// </summary>
public sealed class CanClassNameM25Tests
{
    private const string Post = @"LaraNet\Tests\Authorization\M24GatePost";

    private static ServiceProvider Services() => new ServiceCollection()
        .AddGate<M24GateUser>(static g => g.Define<string>("ping", static (_, _) => true))
        .AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>()
        .AddAuthorizer()
        .BuildServiceProvider();

    private static async Task<int> Status(IServiceProvider services, IRouter router, string user)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/posts/new";
        context.Request.Headers.Accept = "application/json";
        context.Request.Headers["X-User"] = user;
        context.Response.Body = new MemoryStream();
        await new HttpKernel(services, router).HandleAsync(new Request(context.Request), default, context.Response);
        _ = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        return context.Response.StatusCode;
    }

    private static RadixRouter Map(string parameter, string ability = "create")
    {
        var router = new RadixRouter();
        router.Get("/posts/new", static (_, _) => ValueTask.FromResult(Response.Text("form")), _ => new M24SignIn(),
            RouteMiddleware.Named($"can:{ability},{parameter}"));
        return router;
    }

    [Theory]
    [InlineData(Post)]
    [InlineData(@"  " + Post + "  ")] // trim(), as Authorize::getModel does
    public async Task AClassNameParameterRunsThePoliciesAbilityForTheClass(string parameter)
    {
        await using var services = Services();
        var router = Map(parameter);
        GateModelMiddleware.BindAll(router.Endpoints, services);

        // M24GatePostPolicy: create is for admins (user 3), everyone else is denied; no instance is involved.
        Assert.Equal(200, await Status(services, router, "3"));
        Assert.Equal(403, await Status(services, router, "1"));
    }

    [Fact]
    public async Task AGuestIsRefusedByAClassLevelAbility()
    {
        await using var services = Services();
        var router = Map(Post);
        GateModelMiddleware.BindAll(router.Endpoints, services);
        Assert.Equal(403, await Status(services, router, "none"));
    }

    [Fact]
    public void AnUnknownClassNameIsRefusedWhenTheRoutesAreBoundNamingWhatIsRegistered()
    {
        using var services = Services();
        var router = Map(@"App\Models\Nope");
        var error = Assert.Throws<InvalidOperationException>(() => GateModelMiddleware.BindAll(router.Endpoints, services));
        Assert.Contains(@"no policy is registered for the model class 'App\Models\Nope'", error.Message, StringComparison.Ordinal);
        Assert.Contains(Post, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("'" + Post + "'")] // Laravel keeps the quotes in a class name, so it names no class.
    [InlineData(Post + ".Extra")]
    [InlineData(@"\" + Post)] // Laravel's policy map is exact: a leading backslash finds no policy
    [InlineData(@"larANet\TESTS\authorization\m24gatepost")] // and neither does another case
    public void QuotesCasesOrSuffixesAroundAClassNameAreNotTheClass(string parameter)
    {
        using var services = Services();
        var router = Map(parameter);
        Assert.Throws<InvalidOperationException>(() => GateModelMiddleware.BindAll(router.Endpoints, services));
    }

    [Fact]
    public async Task AClassNameNobodyBoundAtStartupBindsOnFirstUse()
    {
        await using var services = Services();
        var router = Map(Post);
        // BindAll never ran: the first request binds it (a registered class is never a 500).
        Assert.Equal(200, await Status(services, router, "3"));
        Assert.Equal(403, await Status(services, router, "1"));
        // An unknown name is a setup mistake, which must not look like a denial.
        Assert.Equal(500, await Status(services, Map(@"App\Models\Nope"), "3"));
    }

    [Fact]
    public void AClassNameMustBeTheOnlyParameter()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new GateModelMiddleware("create", [Post, "other"]));
        Assert.Contains("must be the only parameter", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStartupWithAnUnknownClassNameFails()
    {
        var error = await Record.ExceptionAsync(async () =>
        {
            await using var app = Application.Configure()
                .WithServices(static s => s.AddGate<M24GateUser>(static _ => { }).AddPolicy<M24GateUser, M24GatePost, M24GatePostPolicy>().AddAuthorizer())
                .WithRoutes(static r => r.Map(static router =>
                    router.Get("/posts/new", static (_, _) => ValueTask.FromResult(Response.Text("form")), RouteMiddleware.Named(@"can:create,App\Models\Nope"))))
                .Build();
        });
        Assert.NotNull(error);
        Assert.Contains(@"App\Models\Nope", error.ToString(), StringComparison.Ordinal);
    }

    // Laravel's /^['"](.*)['"]$/ takes mismatched quotes; the name is a literal when the route has no parameter of it.
    [Theory]
    [InlineData("'draft'", "draft")]
    [InlineData("\"draft\"", "draft")]
    [InlineData("'draft\"", "draft")]
    [InlineData("\"draft'", "draft")]
    [InlineData("  'draft'  ", "draft")]
    [InlineData("''", "")]
    public async Task QuotedLiteralsAreParsedAsLaravelParsesThem(string parameter, string literal)
    {
        string? seen = null;
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define<string>("view", (_, what) => { seen = what; return true; }))
            .AddAuthorizer()
            .BuildServiceProvider();
        var router = Map(parameter, "view");
        Assert.Equal(200, await Status(services, router, "1"));
        Assert.Equal(literal, seen);
    }

    [Theory]
    [InlineData("'draft")]
    [InlineData("draft'")]
    [InlineData("'")]
    public async Task AnUnmatchedQuoteIsNotALiteral(string parameter)
    {
        object? seen = "unset";
        await using var services = new ServiceCollection()
            .AddGate<M24GateUser>(g => g.Define<string?>("view", (_, what) => { seen = what; return true; }))
            .AddAuthorizer()
            .BuildServiceProvider();
        Assert.Equal(200, await Status(services, Map(parameter, "view"), "1"));
        Assert.Null(seen);
    }
}
}

namespace App.Models
{
    /// <summary>A model named as in the recording (<c>App\Models\Post</c>), with a policy for class-level abilities.</summary>
    public sealed class Post;
}

namespace LaraNet.Tests.RequestLayer
{
    public sealed class M25ClassPostPolicy : LaraNet.Core.Auth.IResourcePolicy<M24GateUser, App.Models.Post>
    {
        public PolicyResult Authorize(M24GateUser user, App.Models.Post resource, string ability) => false;

        // The recording's PostPolicy: create and viewAny are for user 1.
        public PolicyResult? Authorize(M24GateUser user, string ability) => ability is "create" or "viewAny" ? user.Id == 1 : null;
    }

    /// <summary><c>can_class</c> in the recording: the class-name and quoted-literal parameters against Laravel 12.</summary>
    public sealed class CanClassConformanceM25Tests
    {
        // Laravel answers 403 on every request for these; LaraNet refuses the route when it is bound, naming the problem.
        private static readonly HashSet<string> RefusedAtStartup = ["/cls/lower", "/cls/lead", "/cls/unknown", "/cls/quoted"];

        private static async Task<int> Status(IServiceProvider services, IRouter router, string path, string user)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Request.Headers.Accept = "application/json";
            context.Request.Headers["X-User"] = user;
            context.Response.Body = new MemoryStream();
            await new HttpKernel(services, router).HandleAsync(new Request(context.Request), default, context.Response);
            return context.Response.StatusCode;
        }

        [Fact]
        public async Task ClassNamesAndQuotedLiteralsBehaveAsInLaravel()
        {
            var literals = new List<string?>();
            await using var services = new ServiceCollection()
                .AddGate<M24GateUser>(g => g.Define<string?>("literal", (_, what) => { literals.Add(what); return true; }))
                .AddPolicy<M24GateUser, App.Models.Post, M25ClassPostPolicy>()
                .AddAuthorizer()
                .BuildServiceProvider();
            var router = new RadixRouter();
            static ValueTask<Response> Ok(IServiceProvider _, Request __) => ValueTask.FromResult(Response.Text("ok"));
            var routes = new Dictionary<string, string>
            {
                ["/cls/create"] = @"can:create,App\Models\Post",
                ["/cls/any"] = @"can:viewAny,App\Models\Post",
                ["/cls/lower"] = @"can:create,app\models\post",
                ["/cls/lead"] = @"can:create,\App\Models\Post",
                ["/cls/unknown"] = @"can:create,App\Models\Nope",
                ["/cls/quoted"] = @"can:create,'App\Models\Post'",
                ["/lit/same"] = "can:literal,'draft'",
                ["/lit/mixed1"] = "can:literal,'draft\"",
                ["/lit/mixed2"] = "can:literal,\"draft'",
                ["/lit/open"] = "can:literal,'draft",
                ["/lit/close"] = "can:literal,draft'",
                ["/lit/spaced"] = "can:literal, 'draft' ",
            };
            foreach (var (path, middleware) in routes.Where(static r => !RefusedAtStartup.Contains(r.Key)))
                router.Get(path, Ok, _ => new M24SignIn(), RouteMiddleware.Named(middleware));
            GateModelMiddleware.BindAll(router.Endpoints, services);

            foreach (var @case in M25Recording.Section("can_class").AsArray())
            {
                var path = @case!["path"]!.GetValue<string>();
                var user = @case["user"]!.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture);
                var laravel = @case["status"]!.GetValue<int>();
                if (RefusedAtStartup.Contains(path))
                {
                    Assert.Equal(403, laravel);
                    var refused = new RadixRouter();
                    refused.Get(path, Ok, _ => new M24SignIn(), RouteMiddleware.Named(routes[path]));
                    Assert.Throws<InvalidOperationException>(() => GateModelMiddleware.BindAll(refused.Endpoints, services));
                    continue;
                }
                literals.Clear();
                Assert.True(laravel == await Status(services, router, path, user), $"{path} as user {user}: Laravel {laravel}");
                var expected = @case["arguments"]!.AsArray().Select(static a => a!.AsArray()[0]?.GetValue<string>()).ToList();
                Assert.Equal(expected, literals);
            }
        }
    }
}
