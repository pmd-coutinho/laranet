using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Web;
using LaraNet.Data.Factories;
using LaraNet.Testing;
using LaraNet.Testing.AotProof;
using Microsoft.Extensions.DependencyInjection;

// M19: LaraNet.Testing under Native AOT. A small app (JSON API, Blade page, session form with CSRF, Inertia page, a
// custom middleware and a clock route) is tested in-process through its real pipeline: status, header, fluent JSON,
// session, view and Inertia assertions, the automatic CSRF token and a 419 without it, WithoutMiddleware, time travel,
// and a source-generated model factory (Make, a state, a sequence, Count, Raw). A failed assertion must throw
// AssertionFailedException. Exits 0 only when every check holds.
var builder = Application.Configure()
    .WithServices(services =>
    {
        services.AddWeb();
        services.AddSingleton<StampHeader>();
        services.AddInertia(o =>
        {
            o.JsonTypeInfoResolver = ProofJsonContext.Default;
            o.Ssr.Enabled = false;
        });
        services.AddInertiaMiddleware<ProofInertia>();
    })
    .WithRoutes(routes => routes.Map(router =>
    {
        router.Middleware<StampHeader>().Group(api =>
        {
            api.Get("/api/users/{id:int}", static (_, request) => ValueTask.FromResult(Response.Json(
                new UserDto(request.RouteInt("id"), "Ada Lovelace", ["admin", "author"]), ProofJsonContext.Default.UserDto)));
            api.Get("/time", static (services, _) => ValueTask.FromResult(
                Response.Text(((TimeProvider)services.GetService(typeof(TimeProvider))!).GetUtcNow().ToString("O"))));
        });
        router.Web().Middleware<ProofInertia>().Group(web =>
        {
            web.Get("/profile", static (_, request) => ValueTask.FromResult(
                Views_Profile.Render(request, new ProfileModel("Grace <Hopper>", "Wrote the first compiler."))));
            web.Post("/notes", static (_, request) =>
            {
                request.Session().Put("note", "saved");
                return ValueTask.FromResult(Response.Redirect("/profile"));
            });
            web.Get("/dashboard", static (_, request) => Inertia.Render(request, new DashboardPage
            {
                Title = "Tom & <Jerry>",
                Feed = Inertia.Merge(new List<int> { 1, 2, 3 }),
            }));
        });
    }));

await using var app = TestApplication.Create(builder);

// JSON API, fluent JSON and a custom middleware's header.
(await app.GetAsync("/api/users/7"))
    .AssertOk()
    .AssertHeader("Content-Type", "application/json; charset=utf-8")
    .AssertHeader("X-Stamp", "on")
    .AssertJsonPath("id", 7)
    .AssertJson(json => json.Where("id", 7).WhereType("name", "string").Has("roles", 2).Etc())
    .AssertJsonStructure("""["id","name",{"roles":[]}]""");
(await app.GetAsync("/api/users/x")).AssertNotFound();

// WithoutMiddleware skips the named middleware only.
(await app.WithoutMiddleware<StampHeader>().GetAsync("/api/users/7")).AssertOk().AssertHeaderMissing("X-Stamp");
app.WithMiddleware();

// A Blade view: name, typed model, escaped output.
(await app.GetAsync("/profile"))
    .AssertOk()
    .AssertViewIs("profile")
    .AssertViewHas<ProfileModel>(static m => m.Name == "Grace <Hopper>")
    .AssertSee("Grace <Hopper>")
    .AssertSee("Grace &lt;Hopper&gt;", escape: false);

// A session form: the automatic CSRF token, the session after the redirect, and 419 without the token.
(await app.PostAsync("/notes", [new("title", "x")])).AssertRedirect("/profile").AssertSessionHas("note", "saved");
(await app.WithoutAutomaticCsrfToken().PostAsync("/notes")).AssertStatus(419);
app.WithAutomaticCsrfToken();

// Inertia: a first visit (the root view) and an X-Inertia visit.
(await app.GetAsync("/dashboard")).AssertOk().AssertInertia(page => page
    .Component("Dashboard")
    .Where("title", "Tom & <Jerry>")
    .Has("feed", 3)
    .Etc());
(await app.WithInertia("aot-proof").GetAsync("/dashboard")).AssertOk().AssertHeader("X-Inertia", "true")
    .AssertInertia(page => page.Component("Dashboard").Version("aot-proof").Has("feed", 3).Etc());
app.WithoutInertia();

// Time travel replaces the app's TimeProvider.
var moment = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
(await app.TravelTo(moment).GetAsync("/time")).AssertContent("2030-01-02T03:04:05.0000000+00:00");
app.Travel(5).Days();
(await app.GetAsync("/time")).AssertContent("2030-01-07T03:04:05.0000000+00:00");
app.TravelBack();

// A failed assertion throws the single exception type.
var threw = false;
try
{
    (await app.GetAsync("/api/users/7")).AssertJsonPath("name", "Charles Babbage");
}
catch (AssertionFailedException e) when (e.Message.Contains("Charles Babbage", StringComparison.Ordinal))
{
    threw = true;
}
Require(threw, "a failed assertion throws AssertionFailedException");

// A source-generated factory: Make, a state, a sequence, Count, Raw.
var note = NoteFactory.New().Make();
Require(note.Title.Length > 0 && !note.Pinned, "Make fills the definition");
Require(NoteFactory.New().Pinned().Make().Pinned, "a state applies");
var notes = NoteFactory.New().Sequence(static n => n.Title = "a", static n => n.Title = "b").Count(3).Make();
Require(notes.Count == 3 && notes[0].Title == "a" && notes[1].Title == "b" && notes[2].Title == "a", "a sequence cycles");
Require(NoteFactory.New().Raw(static n => n.Title = "raw")["Title"] as string == "raw", "Raw gives the attributes");

Console.WriteLine("OK: M19 testing helpers under Native AOT (in-process requests, JSON, session, CSRF, Blade view, Inertia, WithoutMiddleware, time travel, factories).");
return 0;

static void Require(bool condition, string what)
{
    if (!condition)
        throw new InvalidOperationException("AOT proof failed: " + what);
}

namespace LaraNet.Testing.AotProof
{
    public sealed record UserDto(int Id, string Name, string[] Roles);

    public sealed record ProfileModel(string Name, string Bio);

    public sealed class Note
    {
        public string Title { get; set; } = "";
        public bool Pinned { get; set; }
    }

    // The model is a plain class, not an EF Core entity: LN264 warns (NoWarn in the project) and the factory has no relations or DbContext.
    public sealed partial class NoteFactory : Factory<Note, NoteFactory>
    {
        protected override void Definition(Note note, FactoryContext f) => note.Title = f.Fake.Sentence(3);

        public NoteFactory Pinned() => State(static n => n.Pinned = true);
    }

    public sealed class StampHeader : IMiddleware
    {
        public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
            => (await next(request)).WithHeader("X-Stamp", "on");
    }

    [InertiaPage("Dashboard")]
    public sealed partial class DashboardPage
    {
        public required string Title { get; init; }
        public required InertiaProp<List<int>> Feed { get; init; }
    }

    public sealed class ProofInertia : HandleInertiaRequests
    {
        public override string? Version(Request request) => "aot-proof";

        public override Func<Request, InertiaRootModel, Response>? RootView(Request request)
            => static (r, model) => Views_App.Render(r, model);
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(UserDto))]
    [JsonSerializable(typeof(List<int>))]
    public sealed partial class ProofJsonContext : JsonSerializerContext;
}
