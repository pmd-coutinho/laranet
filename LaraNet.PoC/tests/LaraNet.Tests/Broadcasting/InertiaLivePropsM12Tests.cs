using System.Text.Json.Nodes;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// Inertia v3 live props against the page objects inertia-laravel 3.8.0 renders for the same props
/// (<c>conformance/broadcast/recorded/live-props.json</c>, written by <c>conformance/laravel-reverb/scripts/live-props.php</c>).
/// </summary>
public sealed class InertiaLivePropsM12Tests
{
    private static readonly Lazy<JsonObject> Golden = new(() =>
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.PoC.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "conformance", "broadcast", "recorded", "live-props.json")))!;
    });

    private sealed class OrderShippedEvent : IShouldBroadcast
    {
        public IReadOnlyList<Channel> BroadcastOn() => [new PrivateChannel("orders.1"), "orders"];
        public string? BroadcastAs() => "order.shipped";
    }

    private static InertiaProps Props() => new InertiaProps()
        .Add("posts", Inertia.Live(() => new[] { 1, 2 }, "PostPublished", "posts"))
        .Add("post", Inertia.Always(() => new JsonObject { ["id"] = 1 }).Live(new[] { "PostUpdated", "PostDeleted" }, new PrivateChannel("posts.1"), 500))
        .Add("stats", Inertia.Defer(() => 3).Live("StatsChanged", new PresenceChannel("room")))
        .Add("opt", Inertia.Optional(() => 4).Live("OptChanged", new object[] { new EncryptedPrivateChannel("vault"), "public-x" }))
        .Add("once", Inertia.Once(() => 5).Live("OnceChanged", new Channel("private-raw")))
        .Add("multi", Inertia.Live(() => 6, "A", "c1").Live("B", "c1").Live("A", "c2").Live("C", new object[] { "c2", new PrivateChannel("c1") }))
        .Add("evented", Inertia.Live(() => 7, new OrderShippedEvent()))
        .Add("plain", () => 8);

    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddInertia(o => o.ExposeSharedPropKeys = false);
        return services.BuildServiceProvider();
    }

    private static async Task<JsonObject> RenderAsync(IServiceProvider services, Dictionary<string, string> headers)
    {
        var request = Request.Create("GET", "/live", headers: headers);
        request.Services = services;
        var page = await Inertia.BuildPageAsync(request, "Live", Props());
        var json = (JsonObject)JsonNode.Parse(page.ToJson())!;
        json.Remove("url");
        json.Remove("version");
        return json;
    }

    [Theory]
    [InlineData("full")]
    [InlineData("partialPosts")]
    [InlineData("partialExceptPosts")]
    public async Task Live_props_metadata_matches_inertia_laravel(string scenario)
    {
        await using var services = Services();
        var headers = new Dictionary<string, string> { ["X-Inertia"] = "true" };
        if (scenario == "partialPosts")
        {
            headers["X-Inertia-Partial-Component"] = "Live";
            headers["X-Inertia-Partial-Data"] = "posts";
        }
        else if (scenario == "partialExceptPosts")
        {
            headers["X-Inertia-Partial-Component"] = "Live";
            headers["X-Inertia-Partial-Except"] = "posts";
        }
        var actual = await RenderAsync(services, headers);
        var expected = Golden.Value[scenario]!;
        Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
        // Laravel's order: liveProps comes after onceProps, last of the metadata.
        Assert.Equal(expected.AsObject().Select(p => p.Key), actual.Select(p => p.Key));
    }

    [Fact]
    public async Task Broadcast_props_resolve_every_prop_and_leave_out_rescued_ones()
    {
        await using var services = Services();
        var payload = await Inertia.BroadcastPropsAsync(services, new InertiaProps()
            .Add("posts", () => new[] { 1, 2 })
            .Add("a.b", 2)
            .Add("nested", new InertiaProps().Add("x", () => "y"))
            .Add("deferred", Inertia.Defer(() => 9))
            .Add("rescued", Inertia.Defer(new Func<int>(() => throw new InvalidOperationException("down")), rescue: true))
            .Add("live", Inertia.Live(() => 10, "X", "c")));
        Assert.True(JsonNode.DeepEquals(Golden.Value["broadcastProps"], payload), payload.ToJsonString());
    }

    [Fact]
    public void Live_and_merge_cannot_be_combined_and_listeners_need_an_event()
    {
        var errors = Golden.Value["errors"]!;
        // Laravel's MergeProp has no live(); LaraNet's merge props refuse it with the same message as the other order.
        Assert.Equal((string?)errors["live then merge"], Assert.Throws<InvalidOperationException>(() => Inertia.Defer(() => 1).Live("X", "c").Merge()).Message);
        Assert.Equal((string?)errors["live then merge"], Assert.Throws<InvalidOperationException>(() => Inertia.Defer(() => 1).Merge().Live("X", "c")).Message);
        Assert.Throws<InvalidOperationException>(() => Inertia.Merge(() => 1).Live("X", "c"));
        Assert.Equal((string?)errors["no event"], Assert.Throws<InvalidOperationException>(() => InertiaLive.Listeners(Inertia.Live(() => 1, null, "c"))).Message);
        Assert.Equal((string?)errors["string event without channel"], Assert.Throws<InvalidOperationException>(() => InertiaLive.Listeners(Inertia.Live(() => 1, "X"))).Message);
        Assert.Throws<InvalidOperationException>(() => Inertia.Scroll(new[] { 1 }).Live("X", "c"));
    }

    [Fact]
    public void An_event_type_gives_its_default_broadcast_name()
    {
        var listeners = InertiaLive.Listeners(Inertia.Live(() => 1, typeof(OrderShippedEvent), new PrivateChannel("orders")));
        Assert.Equal(@"LaraNet\Tests\Broadcasting\InertiaLivePropsM12Tests\OrderShippedEvent", Assert.Single(Assert.Single(listeners).Events));
    }
}
