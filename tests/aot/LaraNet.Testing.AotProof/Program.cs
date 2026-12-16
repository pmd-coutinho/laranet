using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Events;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Queue;
using LaraNet.Core.Web;
using LaraNet.Data.Factories;
using LaraNet.Mail;
using LaraNet.Notifications;
using LaraNet.Testing;
using LaraNet.Testing.AotProof;
using LaraNet.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

// M19: LaraNet.Testing under Native AOT. A small app (JSON API, Blade page, session form with CSRF, Inertia page, a
// custom middleware and a clock route) is tested in-process through its real pipeline: status, header, fluent JSON,
// session, view and Inertia assertions, the automatic CSRF token and a 419 without it, WithoutMiddleware, time travel,
// a source-generated model factory (Make, a state, a sequence, Count, Raw), and (phase 2a) the Event, Queue and Bus
// fakes on M16's dispatchers, and (phase 2b) the Mail and Notification fakes on M18's mail manager and notification
// dispatcher with the mailable assertions, all of which need the LaraNet.Testing.Hooks feature switch the project file sets. A failed
// assertion must throw AssertionFailedException. Exits 0 only when every check holds.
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
        services.AddEvents();
        services.AddQueue(static q => q.AddSync());
        services.AddMail(static mail =>
        {
            mail.Default = "array";
            mail.AddArray("array");
            mail.From = new Address("shop@example.com", "Shop");
        });
        services.AddNotifications(static n => n.Extend("proof", static _ => new ProofChannel()));
    })
    .WithRoutes(routes => routes.Map(router =>
    {
        router.Middleware<StampHeader>().Group(api =>
        {
            api.Get("/api/users/{id:int}", static (_, request) => ValueTask.FromResult(Response.Json(
                new UserDto(request.RouteInt("id"), "Ada Lovelace", ["admin", "author"]), ProofJsonContext.Default.UserDto)));
            api.Post("/orders/{id:int}", static async (services, request) =>
            {
                var id = request.RouteInt("id");
                await ((EventDispatcher)services.GetService(typeof(EventDispatcher))!).DispatchAsync(new OrderPlaced(id), services);
                await request.Dispatch(new ShipOrder(id)).OnQueue("shipping");
                return Response.Text("placed");
            });
            api.Post("/ship/{id:int}", static async (services, request) =>
            {
                var id = request.RouteInt("id");
                await ((IMailManager)services.GetService(typeof(IMailManager))!).To("ana@example.com").SendAsync(new ShippedMail { OrderId = id });
                await ((INotificationDispatcher)services.GetService(typeof(INotificationDispatcher))!).SendAsync(new Customer(id), new ShippedNotice());
                return Response.Text("shipped");
            });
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

// Phase 2a: the Event, Queue and Bus fakes on M16's real dispatchers.
using (var events = Event.Fake(app))
using (var queue = Queue.Fake(app))
{
    (await app.PostAsync("/orders/5")).AssertOk().AssertContent("placed");
    events.AssertDispatched<OrderPlaced>(static e => e.Id == 5);
    events.AssertNotDispatched<OrderPlaced>(static e => e.Id == 6);
    queue.AssertPushedOn<ShipOrder>("shipping", static job => job.OrderId == 5);
    queue.AssertCount(1);
    Require(Message(() => events.AssertNothingDispatched()) == "1 unexpected events were dispatched:\n\n- LaraNet.Testing.AotProof.OrderPlaced dispatched 1 time\n",
        "the event fake's message");
    Require(Message(() => queue.AssertNotPushed<ShipOrder>()) == "The unexpected [LaraNet.Testing.AotProof.ShipOrder] job was pushed.", "the queue fake's message");
}
using (var bus = Bus.Fake(app))
{
    (await app.PostAsync("/orders/6")).AssertOk();
    bus.AssertDispatched<ShipOrder>(static job => job.OrderId == 6 && job.QueueName == "shipping");
    Require(Message(() => bus.AssertDispatchedSync<ShipOrder>()) == "The expected [LaraNet.Testing.AotProof.ShipOrder] job was not dispatched synchronously.",
        "the bus fake's message");
}
// Restored: the sync queue runs the job again.
ShipOrder.Shipped = 0;
(await app.PostAsync("/orders/7")).AssertOk();
Require(ShipOrder.Shipped == 7, "the fakes restore the dispatchers");

// Phase 2b: the Mail and Notification fakes on M18's mail manager and notification dispatcher.
var array = (LaraNet.Mail.Transport.ArrayTransport)((IMailManager)app.Services.GetService(typeof(IMailManager))!).Mailer().Transport;
using (var mail = LaraNet.Testing.Fakes.Mail.Fake(app))
using (var notifications = LaraNet.Testing.Fakes.Notification.Fake(app))
{
    (await app.PostAsync("/ship/8")).AssertOk().AssertContent("shipped");
    mail.AssertSent<ShippedMail>("ana@example.com");
    mail.AssertSent<ShippedMail>(static m => m.OrderId == 8);
    mail.AssertNothingQueued();
    Require(Message(() => mail.AssertNotSent<ShippedMail>()) == "The unexpected [LaraNet.Testing.AotProof.ShippedMail] mailable was sent.", "the mail fake's message");
    mail.Sent<ShippedMail>()[0].AssertHasSubject("Order 8 shipped").AssertFrom("shop@example.com").AssertSeeInHtml(app, "Order <b>8</b>", escape: false);
    notifications.AssertSentTo<ShippedNotice>(new Customer(8), static (n, channels) => channels.Count == 1 && channels[0] == "proof");
    Require(Message(() => notifications.AssertCount(2)) == "Expected 2 notifications to be sent, but 1 were sent.", "the notification fake's message");
    Require(array.Messages.Count == 0, "nothing reaches the transport under the fakes");
}
(await app.PostAsync("/ship/9")).AssertOk();
Require(array.Messages.Count == 1 && ProofChannel.Sent == 1, "the fakes restore the mail manager and the notification dispatcher");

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

Console.WriteLine("OK: M19 testing helpers under Native AOT (in-process requests, JSON, session, CSRF, Blade view, Inertia, WithoutMiddleware, time travel, factories, Event/Queue/Bus/Mail/Notification fakes).");
return 0;

static string? Message(Action assertion)
{
    try
    {
        assertion();
        return null;
    }
    catch (AssertionFailedException e)
    {
        return e.Message;
    }
}

static void Require(bool condition, string what)
{
    if (!condition)
        throw new InvalidOperationException("AOT proof failed: " + what);
}

namespace LaraNet.Testing.AotProof
{
    public sealed record UserDto(int Id, string Name, string[] Roles);

    public sealed record ProfileModel(string Name, string Bio);

    public sealed class OrderPlaced(int id)
    {
        public int Id { get; } = id;
    }

    public sealed class ShipOrder(int orderId) : Job, IShouldQueue
    {
        public static int Shipped;

        public int OrderId { get; } = orderId;

        public void Handle() => Shipped = OrderId;
    }

    public sealed class ShippedMail : Mailable
    {
        public int OrderId { get; set; }

        public override Envelope? Envelope() => new() { From = new Address("shop@example.com", "Shop"), Subject = $"Order {OrderId} shipped" };

        public override Content? Content() => new() { HtmlString = $"<p>Order <b>{OrderId}</b> is on its way.</p>" };
    }

    public sealed class Customer(int id) : INotifiable, IMailRecipient
    {
        public string? NotifiableKey { get; } = id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public string Email => "customer@example.com";

        public string? Name => null;
    }

    public sealed class ShippedNotice : LaraNet.Notifications.Notification
    {
        public override IReadOnlyList<string> Via(INotifiable notifiable) => ["proof"];
    }

    public sealed class ProofChannel : INotificationChannel
    {
        public static int Sent;

        public Task<object?> SendAsync(INotifiable notifiable, LaraNet.Notifications.Notification notification, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sent);
            return Task.FromResult<object?>(null);
        }
    }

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
