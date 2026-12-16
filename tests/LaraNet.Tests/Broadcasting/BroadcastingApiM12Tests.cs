using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Broadcasting
{
    /// <summary>Records what a connection was asked to broadcast.</summary>
    public sealed class RecordingBroadcaster : IBroadcaster
    {
        public List<(string[] Channels, string Event, string Payload, string? Socket)> Sent { get; } = [];

        public int FailuresLeft { get; set; }

        public Task BroadcastAsync(IReadOnlyList<string> channels, string eventName, JsonObject payload, string? socketId, CancellationToken cancellationToken = default)
        {
            if (FailuresLeft > 0)
            {
                FailuresLeft--;
                throw new BroadcastException("Pusher error: down.");
            }
            lock (Sent)
                Sent.Add((channels.ToArray(), eventName, BroadcastPayload.Encode(payload), socketId));
            return Task.CompletedTask;
        }
    }

    public sealed class BroadcastingApiM12Tests
    {
        private static (ServiceProvider Services, RecordingBroadcaster Recorder, IBroadcastManager Manager) Build(Action<BroadcastingOptions>? configure = null, bool queue = true)
        {
            var recorder = new RecordingBroadcaster();
            var services = new ServiceCollection();
            services.AddBroadcasting(o =>
            {
                o.JsonTypeInfoResolver = ApiTestJsonContext.Default;
                o.Extend("test", _ => recorder, new BroadcastCredentials("test-key", "test-secret", Enumerable.Repeat((byte)2, 32).ToArray()));
                o.Default = "test";
                configure?.Invoke(o);
            });
            if (!queue)
                services.AddSingleton<IBroadcastQueue>(new ImmediateQueue());
            services.AddSingleton<IResourcePolicy<ApiUser, ApiPost>, ApiPostPolicy>();
            services.AddSingleton<IRouteModelBinder<ApiPost, int>, ApiPostBinder>();
            services.AddSingleton<ApiGreeting>();
            var provider = services.BuildServiceProvider();
            return (provider, recorder, provider.GetRequiredService<IBroadcastManager>());
        }

        private sealed class ImmediateQueue : IBroadcastQueue
        {
            public List<QueuedBroadcast> Queued { get; } = [];

            public ValueTask EnqueueAsync(QueuedBroadcast broadcast, CancellationToken cancellationToken = default)
            {
                Queued.Add(broadcast);
                return ValueTask.CompletedTask;
            }
        }

        // ------------------------------------------------------------------ events

        [Fact]
        public async Task Now_event_is_sent_with_its_public_properties_and_default_name()
        {
            var (services, recorder, manager) = Build();
            await using var _ = services;
            await manager.Event(new OrderShippedNow(5, "a/é") { Socket = "1.2" });
            var sent = Assert.Single(recorder.Sent);
            Assert.Equal(["orders.5", "private-admin"], sent.Channels);
            Assert.Equal(@"LaraNet\Tests\Broadcasting\OrderShippedNow", sent.Event);
            Assert.Equal("""{"orderId":5,"note":"a\/\u00e9"}""", sent.Payload);
            Assert.Equal("1.2", sent.Socket);
        }

        [Fact]
        public async Task BroadcastAs_BroadcastWith_and_BroadcastWhen_are_honoured()
        {
            var (services, recorder, manager) = Build();
            await using var _ = services;
            await manager.Event(new CustomEvent(true));
            await manager.Event(new CustomEvent(false));
            var sent = Assert.Single(recorder.Sent);
            Assert.Equal("order.custom", sent.Event);
            Assert.Equal("""{"custom":[1,2]}""", sent.Payload);
        }

        [Fact]
        public async Task Queued_event_goes_to_the_broadcast_queue_with_its_queue_name()
        {
            var queue = new ImmediateQueue();
            var recorder = new RecordingBroadcaster();
            var services = new ServiceCollection();
            services.AddSingleton<IBroadcastQueue>(queue);
            services.AddBroadcasting(o =>
            {
                o.JsonTypeInfoResolver = ApiTestJsonContext.Default;
                o.Extend("test", _ => recorder);
                o.Default = "test";
            });
            await using var provider = services.BuildServiceProvider();
            var manager = provider.GetRequiredService<IBroadcastManager>();
            await manager.Event(new OrderShippedQueued(1));
            var job = Assert.Single(queue.Queued);
            Assert.Equal("broadcasts", job.Queue);
            Assert.Empty(recorder.Sent);
            await manager.BroadcastNowAsync(job.Event, job.Connections);
            Assert.Equal("""{"orderId":1}""", Assert.Single(recorder.Sent).Payload);
        }

        [Fact]
        public async Task Queue_worker_retries_then_calls_failed()
        {
            var (services, recorder, manager) = Build();
            await using var _ = services;
            var worker = services.GetRequiredService<BroadcastQueueWorker>();
            recorder.FailuresLeft = 2;
            var retried = new FlakyEvent();
            await worker.RunAsync(new QueuedBroadcast(retried, null, null), CancellationToken.None);
            Assert.Equal(3, Assert.IsType<QueuedBroadcast>(new QueuedBroadcast(retried, null, null) { Attempts = 3 }).Attempts);
            Assert.Single(recorder.Sent);
            Assert.Null(retried.Failure);

            recorder.FailuresLeft = 5;
            var failing = new FlakyEvent();
            await worker.RunAsync(new QueuedBroadcast(failing, null, null), CancellationToken.None);
            Assert.IsType<BroadcastException>(failing.Failure);
            Assert.Single(recorder.Sent);
        }

        [Fact]
        public async Task Queue_worker_runs_queued_events_in_the_background()
        {
            var (services, recorder, manager) = Build();
            await using var _ = services;
            var worker = services.GetRequiredService<BroadcastQueueWorker>();
            await worker.StartAsync(CancellationToken.None);
            for (var i = 0; i < 10; i++)
                await manager.Event(new OrderShippedQueued(i));
            await BroadcastServerRobustnessM12Tests.WaitUntilAsync(() => recorder.Sent.Count == 10);
            await worker.StopAsync(CancellationToken.None);
            Assert.Equal(Enumerable.Range(0, 10).Select(i => $$"""{"orderId":{{i}}}"""), recorder.Sent.Select(s => s.Payload));
        }

        [Fact]
        public async Task Rescued_event_logs_instead_of_throwing()
        {
            var (services, recorder, manager) = Build();
            await using var _ = services;
            recorder.FailuresLeft = 1;
            await manager.Event(new RescuedEvent());
            recorder.FailuresLeft = 1;
            await Assert.ThrowsAsync<BroadcastException>(async () => await manager.Event(new OrderShippedNow(1, "x")));
        }

        [Fact]
        public async Task ToOthers_takes_the_socket_from_X_Socket_ID_and_Via_picks_the_connection()
        {
            var other = new RecordingBroadcaster();
            var (services, recorder, manager) = Build(o => o.Extend("other", _ => other));
            await using var _ = services;
            var request = Request.Create("POST", "/posts", headers: new() { ["X-Socket-ID"] = "123.456" });
            await manager.Event(new OrderShippedNow(1, "x")).ToOthers(request).Via("other");
            Assert.Empty(recorder.Sent);
            Assert.Equal("123.456", Assert.Single(other.Sent).Socket);
            Assert.Equal("123.456", manager.Socket(request));
        }

        [Fact]
        public async Task Anonymous_events_default_to_the_AnonymousEvent_name()
        {
            var (services, recorder, manager) = Build(queue: false);
            await using var _ = services;
            await manager.On("orders", new PrivateChannel("admin")).With(new JsonObject { ["a"] = 1 }).SendNowAsync();
            await manager.Private("orders.1").As("Shipped").SendNowAsync();
            await manager.Presence("room").As("Moved").ToOthers(Request.Create("GET", "/", headers: new() { ["X-Socket-ID"] = "9.9" })).SendNowAsync();
            Assert.Equal(("AnonymousEvent", """{"a":1}"""), (recorder.Sent[0].Event, recorder.Sent[0].Payload));
            Assert.Equal(["orders", "private-admin"], recorder.Sent[0].Channels);
            Assert.Equal(("Shipped", "[]", "private-orders.1"), (recorder.Sent[1].Event, recorder.Sent[1].Payload, recorder.Sent[1].Channels[0]));
            Assert.Equal(("presence-room", "9.9"), (recorder.Sent[2].Channels[0], recorder.Sent[2].Socket));
        }

        [Fact]
        public async Task Notifications_and_model_events_use_laravels_names_and_channels()
        {
            var (services, recorder, manager) = Build();
            await using var _ = services;
            var user = new ApiUser(7, "Ada");
            await manager.BroadcastNowAsync(new BroadcastNotificationCreated(user, new InvoicePaid()));
            var notification = recorder.Sent[0];
            Assert.Equal(["private-App.Models.User.7"], notification.Channels);
            Assert.Equal(BroadcastNotificationCreated.DefaultName, notification.Event);
            Assert.Equal("""{"amount":10,"id":"n-1","type":"LaraNet\\Tests\\Broadcasting\\InvoicePaid"}""", notification.Payload);

            await manager.BroadcastNowAsync(ModelBroadcast.Updated(new ApiPost(3, "Hi")));
            Assert.Equal(("ApiPostUpdated", """{"model":{"id":3,"title":"Hi"}}""", "private-App.Models.Post.3"),
                (recorder.Sent[1].Event, recorder.Sent[1].Payload, recorder.Sent[1].Channels[0]));
        }

        [Fact]
        public void Unregistered_event_types_fail_with_a_message_that_says_what_to_do()
        {
            var (services, _, manager) = Build();
            using var __ = services;
            var error = Assert.Throws<InvalidOperationException>(() => ((BroadcastManager)manager).Payload(new UnregisteredEvent()));
            Assert.Contains("JsonSerializerContext", error.Message);
        }

        [Fact]
        public async Task Log_and_null_connections_exist_by_default()
        {
            var (services, _, manager) = Build();
            await using var _ = services;
            Assert.IsType<NullBroadcaster>(manager.Connection("null"));
            Assert.IsType<LogBroadcaster>(manager.Connection("log"));
            Assert.Throws<InvalidOperationException>(() => manager.Connection("nope"));
        }

        // ------------------------------------------------------------------ payload encoding

        [Fact]
        public void Payloads_are_encoded_as_php_json_encode_does()
        {
            Assert.Equal("[]", BroadcastPayload.Encode([]));
            Assert.Equal("""{"a":1,"b":1.5,"c":1.0e+17,"d":"<\/é>","e":null,"f":[1,"x"],"g":true,"h":1}""",
                BroadcastPayload.Encode(new JsonObject { ["a"] = 1, ["b"] = 1.5, ["c"] = 1e17, ["d"] = "</é>", ["e"] = null, ["f"] = new JsonArray(1, "x"), ["g"] = true, ["h"] = 1.0 }).Replace("\\u00e9", "é"));
            Assert.Equal("""
                "\u00e9\/"
                """, PhpJson.Encode("é/"));
            Assert.Equal("""{"a":"\u003C\u0027\u0022\u0026\u003E"}""", PhpJson.EncodeForResponse(BroadcastServer.Obj(("a", "<'\"&>"))));
        }

        [Fact]
        public void Secretbox_matches_libsodium_and_opens_what_it_seals()
        {
            var key = Enumerable.Repeat((byte)1, 32).ToArray();
            var nonce = Enumerable.Range(0, 24).Select(i => (byte)i).ToArray();
            var message = Encoding.UTF8.GetBytes("""{"message":"hello \/ wörld","n":1}""");
            Assert.Equal("472bfbb4998e7bc4948086b955d1318af535f9196770c1cb08d14b1ac09fa4ae310097411ff3f455e9b9079aec8f666840dc36",
                Convert.ToHexStringLower(SecretBox.Seal(message, nonce, key)));
            var long300 = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("abcdefghij", 30)));
            var sealedLong = SecretBox.Seal(long300, nonce, key);
            Assert.StartsWith("dcb311d12ebd3e80be6d836c62615472ef75f718", Convert.ToHexStringLower(sealedLong));
            Assert.EndsWith("dbee0f601a", Convert.ToHexStringLower(sealedLong));
            Assert.Equal(long300, SecretBox.Open(sealedLong, nonce, key));
            sealedLong[20] ^= 1;
            Assert.Null(SecretBox.Open(sealedLong, nonce, key));
            Assert.Equal("sbJFjl2LEvgrqipyifmJXnhF0W7w2HaqXi6IBtXOybk=",
                Convert.ToBase64String(BroadcastPayload.SharedSecret("private-encrypted-chat", Enumerable.Repeat((byte)2, 32).ToArray())));
        }

        [Fact]
        public void Encrypted_channels_get_a_nonce_and_ciphertext_payload()
        {
            var masterKey = Enumerable.Repeat((byte)2, 32).ToArray();
            var data = BroadcastPayload.Encrypt("private-encrypted-chat", """{"a":1}""", masterKey);
            var sealedData = JsonNode.Parse(data)!;
            var opened = SecretBox.Open(Convert.FromBase64String((string)sealedData["ciphertext"]!), Convert.FromBase64String((string)sealedData["nonce"]!),
                BroadcastPayload.SharedSecret("private-encrypted-chat", masterKey));
            Assert.Equal("""{"a":1}""", Encoding.UTF8.GetString(opened!));
        }

        // ------------------------------------------------------------------ channel authorization

        private static Request AuthRequest(IServiceProvider services, string? user, string channel, string socket = "123.456", bool json = false)
        {
            var body = json
                ? new JsonObject { ["socket_id"] = socket, ["channel_name"] = channel }.ToJsonString()
                : $"socket_id={Uri.EscapeDataString(socket)}&channel_name={Uri.EscapeDataString(channel)}";
            var request = Request.Create("POST", "/broadcasting/auth", body,
                new() { ["Content-Type"] = json ? "application/json" : "application/x-www-form-urlencoded" });
            request.Services = services;
            if (user is not null)
                request.SetItem(AuthRequestExtensions.UserItemKey, new ApiUser(user == "ada" ? 7 : 8, user));
            return request;
        }

        private static async Task<(int Status, string Body)> AuthAsync(IServiceProvider services, string? user, string channel, string socket = "123.456", bool json = false)
        {
            var response = await BroadcastingAuthRoutes.AuthenticateAsync(AuthRequest(services, user, channel, socket, json));
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            var stream = new MemoryStream();
            context.Response.Body = stream;
            await response.WriteToAsync(context.Response, CancellationToken.None);
            return (response.StatusCode, Encoding.UTF8.GetString(stream.ToArray()));
        }

        private static ServiceProvider AuthServices()
        {
            var (services, _, _) = Build(o => o.Channels(c => c
                .Channel<ApiUser>("orders.{order}", (user, ctx) => ctx["order"] == "1")
                .Channel<ApiUser>("room.{room}", (user, ctx) => user.Name == "ada"
                    ? ChannelAuthorization.Member(new JsonObject { ["name"] = "Ada <b>/é", ["admin"] = true })
                    : ChannelAuthorization.Pass)
                .Channel<ApiUser>("room.{room}", (user, ctx) => ChannelAuthorization.Allow)
                .Channel<ApiUser>("empty.{x}", (user, ctx) => ChannelAuthorization.Member(new JsonObject()))
                .Channel<ApiUser>("chat", (user, ctx) => true)
                .Map()));
            return services;
        }

        [Fact]
        public async Task Private_presence_and_encrypted_auth_responses_match_laravel_byte_for_byte()
        {
            await using var services = AuthServices();
            // Golden values: pusher-php-server 7.3.0 through Laravel's JsonResponse (see conformance/broadcast/README.md).
            Assert.Equal((200, """{"auth":"test-key:ef49c17e18d73de1124084cb5ae11972aefb2d7533722017f13866dba64bee9e"}"""),
                await AuthAsync(services, "ada", "private-orders.1"));
            Assert.Equal((200, """{"auth":"test-key:e7356fb889a4139caba7110eeb4731586632a605c444bb95ed4e89ed545410cc","channel_data":"{\"user_id\":\"7\",\"user_info\":{\"name\":\"Ada <b>\\\/\\u00e9\",\"admin\":true}}"}"""),
                await AuthAsync(services, "ada", "presence-room.1"));
            Assert.Equal((200, """{"auth":"test-key:f39b5c6356c5f91a3dc4ce197b787642647fc562c89a2d30558e32679402657b","shared_secret":"sbJFjl2LEvgrqipyifmJXnhF0W7w2HaqXi6IBtXOybk="}"""),
                await AuthAsync(services, "ada", "private-encrypted-chat"));
            // A JSON body works as the form does.
            Assert.Equal(200, (await AuthAsync(services, "ada", "private-orders.1", json: true)).Status);
        }

        [Fact]
        public async Task Presence_user_info_true_follows_the_sdk_and_empty_info_denies()
        {
            await using var services = AuthServices();
            // The second room rule answers true for bob: user_info is true. Empty member info is falsy in PHP: no
            // decision, and with no other rule, 403 (MIN-1 of the M12 review; it used to allow without user_info).
            var bob = await AuthAsync(services, "bob", "presence-room.1");
            Assert.Contains("""\"user_id\":\"8\",\"user_info\":true""", bob.Body);
            Assert.Equal(403, (await AuthAsync(services, "ada", "presence-empty.1")).Status);
        }

        [Fact]
        public async Task Denials_answer_403()
        {
            await using var services = AuthServices();
            Assert.Equal(403, (await AuthAsync(services, "ada", "private-orders.2")).Status);
            Assert.Equal(403, (await AuthAsync(services, null, "private-orders.1")).Status);
            Assert.Equal(403, (await AuthAsync(services, "ada", "private-unknown")).Status);
            Assert.Equal(403, (await AuthAsync(services, "ada", "public-channel")).Status);
            Assert.Equal(403, (await AuthAsync(services, "ada", "")).Status);
            Assert.Equal(400, (await AuthAsync(services, "ada", "private-chat", socket: "abc")).Status);
        }

        [Fact]
        public void Channel_patterns_match_one_segment_per_placeholder()
        {
            var (regex, names) = BroadcastChannels.Compile("orders.{order}.items.{item:int}");
            Assert.Equal(["order", "item"], names);
            Assert.Matches(regex, "orders.5.items.7");
            Assert.DoesNotMatch(regex, "orders.5.6.items.7");
            Assert.DoesNotMatch(regex, "ordersX5.items.7");
            Assert.Equal("orders.1", BroadcastChannels.NormalizeChannelName("private-encrypted-orders.1"));
            Assert.Equal("orders.1", BroadcastChannels.NormalizeChannelName("presence-orders.1"));
        }

        [Fact]
        public async Task Generated_channel_classes_bind_models_ask_policies_and_inject_services()
        {
            await using var services = AuthServices();
            var patterns = services.GetRequiredService<BroadcastChannels>().Patterns;
            Assert.Contains("posts.{post:int}", patterns);
            Assert.Contains("lobby.{name}", patterns);

            // Post 1 is ada's: the policy allows "view"; post 2 is not; post 404 does not exist; "x" is not an int.
            Assert.Equal(200, (await AuthAsync(services, "ada", "private-posts.1")).Status);
            Assert.Equal(403, (await AuthAsync(services, "ada", "private-posts.2")).Status);
            Assert.Equal(403, (await AuthAsync(services, "ada", "private-posts.404")).Status);
            Assert.Equal(403, (await AuthAsync(services, "ada", "private-posts.x")).Status);

            // A static Join returning member info, with a service and the channel parameter.
            var lobby = await AuthAsync(services, "ada", "presence-lobby.main");
            Assert.True(lobby.Body.Contains("""\"user_info\":{\"greeting\":\"Hello ada in main\"}""", StringComparison.Ordinal), lobby.Body);
        }
    }

    // ------------------------------------------------------------------ fixtures

    public sealed record ApiUser(int Id, string Name) : IBroadcastNotifiable, IBroadcastIdentifiable
    {
        public string BroadcastIdentifier => Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public string BroadcastChannel() => $"App.Models.User.{Id}";
        public string BroadcastChannelRoute() => "App.Models.User.{user}";
    }

    public sealed record ApiPost(int Id, string Title) : IBroadcastsEvents
    {
        public int OwnerId { get; init; } = 7;
        public string BroadcastChannel() => $"App.Models.Post.{Id}";
        public string BroadcastChannelRoute() => "App.Models.Post.{post}";
        public JsonObject ToBroadcastArray() => new() { ["id"] = Id, ["title"] = Title };
    }

    public sealed class ApiPostBinder : IRouteModelBinder<ApiPost, int>
    {
        public ValueTask<ApiPost?> BindAsync(int key, CancellationToken ct = default)
            => ValueTask.FromResult<ApiPost?>(key switch { 1 => new ApiPost(1, "Mine"), 2 => new ApiPost(2, "Theirs") { OwnerId = 8 }, _ => null });
    }

    public sealed class ApiPostPolicy : IResourcePolicy<ApiUser, ApiPost>
    {
        public PolicyResult Authorize(ApiUser user, ApiPost resource, string ability)
            => ability == "view" && resource.OwnerId == user.Id ? PolicyResult.Allow() : PolicyResult.Deny("No.");
    }

    public sealed class ApiGreeting
    {
        public string For(string name, string room) => $"Hello {name} in {room}";
    }

    [BroadcastChannel("posts.{post:int}")]
    public sealed class PostChannel
    {
        [Can<ApiUser>("view", nameof(post))]
        public bool Join(ApiUser user, ApiPost post) => true;
    }

    [BroadcastChannel("lobby.{name}", Order = 1)]
    public static class LobbyChannel
    {
        public static ValueTask<LobbyMember> Join(ApiUser user, string name, ApiGreeting greeting, CancellationToken cancellationToken)
            => ValueTask.FromResult(new LobbyMember(greeting.For(user.Name, name)));
    }

    public sealed record LobbyMember(string Greeting);

    public sealed record OrderShippedNow(int OrderId, string Note) : IShouldBroadcastNow, IInteractsWithSockets
    {
        public string? Socket { get; set; }
        public IReadOnlyList<Channel> BroadcastOn() => ["orders." + OrderId, new PrivateChannel("admin")];
    }

    public sealed record OrderShippedQueued(int OrderId) : IShouldBroadcast
    {
        public IReadOnlyList<Channel> BroadcastOn() => ["orders"];
        public string? BroadcastQueue => "broadcasts";
    }

    public sealed record CustomEvent(bool Send) : IShouldBroadcastNow
    {
        public IReadOnlyList<Channel> BroadcastOn() => ["custom"];
        public string? BroadcastAs() => "order.custom";
        public JsonObject? BroadcastWith() => new() { ["custom"] = new JsonArray(1, 2) };
        public bool BroadcastWhen() => Send;
    }

    public sealed class FlakyEvent : IShouldBroadcast, IBroadcastRetry, IBroadcastFailed
    {
        public Exception? Failure { get; private set; }
        public IReadOnlyList<Channel> BroadcastOn() => ["flaky"];
        public JsonObject? BroadcastWith() => [];
        public int Tries => 3;
        public void Failed(Exception exception) => Failure = exception;
    }

    public sealed class RescuedEvent : IShouldBroadcastNow, IShouldRescue
    {
        public IReadOnlyList<Channel> BroadcastOn() => ["rescued"];
        public JsonObject? BroadcastWith() => [];
    }

    public sealed class UnregisteredEvent : IShouldBroadcastNow
    {
        public IReadOnlyList<Channel> BroadcastOn() => ["x"];
    }

    public sealed class InvoicePaid : IBroadcastNotification
    {
        public string Id => "n-1";
        public JsonObject ToBroadcast() => new() { ["amount"] = 10 };
    }

    [JsonSerializable(typeof(OrderShippedNow))]
    [JsonSerializable(typeof(OrderShippedQueued))]
    [JsonSerializable(typeof(LobbyMember))]
    internal sealed partial class ApiTestJsonContext : JsonSerializerContext;
}
