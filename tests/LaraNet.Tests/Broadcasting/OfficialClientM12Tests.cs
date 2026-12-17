using System.Diagnostics;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Broadcasting;
using LaraNet.Core.Broadcasting.Server;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Broadcasting;

/// <summary>
/// The official clients (laravel-echo 2.6.3 with pusher-js 8.6.0, from samples/Publishing/Publishing.App/node_modules) against a LaraNet
/// app that serves the websocket and <c>/broadcasting/auth</c> on one port: public, private, presence, encrypted
/// channels, whispers, notifications and a denied private channel.
/// </summary>
public sealed class OfficialClientM12Tests
{
    private const string Key = "echo-key";

    /// <summary>Signs in the user named in <c>X-Test-User</c> (the session's job in a real app).</summary>
    private sealed class HeaderUser : IMiddleware
    {
        public ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
        {
            if (request.Header("X-Test-User") is { } name)
                request.SetItem(AuthRequestExtensions.UserItemKey, new ApiUser(name == "ada" ? 7 : 8, name));
            return next(request);
        }
    }

    private static string AppDirectory
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LaraNet.slnx")))
                directory = directory.Parent;
            return Path.Combine(directory!.FullName, "samples", "Publishing", "Publishing.App");
        }
    }

    [InertiaPageGeneratorM11Tests.NodeFact]
    public async Task Echo_and_pusher_js_work_unchanged_against_laranet()
    {
        var modules = Path.Combine(AppDirectory, "node_modules");
        Assert.True(Directory.Exists(Path.Combine(modules, "laravel-echo")) && Directory.Exists(Path.Combine(modules, "pusher-js")),
            $"The official clients come from the PoC app's npm packages: run `npm ci` in {AppDirectory}, or set LARANET_SKIP_NODE_TESTS=1.");

        var masterKey = Enumerable.Repeat((byte)9, 32).ToArray();
        var app = new BroadcastApplication { Id = "1", Key = Key, Secret = "echo-secret" };
        await using var application = Application.Configure()
            .WithServices(s =>
            {
                s.AddBroadcastServer(o => o.Apps.Add(app));
                s.AddBroadcasting(o =>
                {
                    o.AddServer("laranet", app, masterKey);
                    o.Default = "laranet";
                    o.Channels(c => c
                        .Channel<ApiUser>("orders.{id}", (user, ctx) => ctx["id"] == "1")
                        .Channel<ApiUser>("vault", (user, ctx) => true)
                        .Channel<ApiUser>("chat", (user, ctx) => true)
                        .Channel<ApiUser>("App.Models.User.{id}", (user, ctx) => ctx["id"] == user.BroadcastIdentifier)
                        .Channel<ApiUser>("room", (user, ctx) => ChannelAuthorization.Member(new JsonObject { ["name"] = user.Name })));
                });
                s.AddSingleton<HeaderUser>();
            })
            .WithRoutes(r => r.Map(router =>
            {
                router.MapBroadcastServer();
                router.Post("/broadcasting/auth", (_, request) => BroadcastingAuthRoutes.AuthenticateAsync(request), MiddlewareFactory.For<HeaderUser>());
            }))
            .Build();
        var port = TestPorts.Free();
        await using var host = await BrowserHost.StartAsync(application, port);
        var manager = application.Services.GetRequiredService<IBroadcastManager>();

        using var node = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("LARANET_NODE") ?? "node")
        {
            ArgumentList = { Path.Combine(AppDirectory, "..", "..", "..", "tests", "LaraNet.Tests", "Broadcasting", "echo-client.mjs"), modules, port.ToString(System.Globalization.CultureInfo.InvariantCulture), Key },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        })!;
        var lines = new List<JsonObject>();
        var stderr = node.StandardError.ReadToEndAsync();
        try
        {
            string? line;
            while ((line = await node.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40))) is not null)
            {
                var message = (JsonObject)JsonNode.Parse(line)!;
                lines.Add(message);
                if ((string?)message["kind"] == "ready")
                {
                    await manager.On("orders").As("OrderShipped").With(new JsonObject { ["id"] = 1 }).SendNowAsync();
                    await manager.Private("orders.1").As(@"App\Events\OrderUpdated").With(new JsonObject { ["status"] = "paid" }).SendNowAsync();
                    await manager.On(new EncryptedPrivateChannel("vault")).As("Secret").With(new JsonObject { ["code"] = "1234/é" }).SendNowAsync();
                    await manager.BroadcastNowAsync(new BroadcastNotificationCreated(new ApiUser(7, "ada"), new InvoicePaid()));
                }
                if ((string?)message["kind"] is "done" or "timeout")
                    break;
            }
        }
        finally
        {
            if (!node.HasExited)
                node.Kill(entireProcessTree: true);
        }
        var log = string.Join("\n", lines.Select(l => l.ToJsonString())) + "\n" + await stderr;
        string? Value(string kind) => lines.FirstOrDefault(l => (string?)l["kind"] == kind)?["value"]?.ToJsonString();

        // Every check carries the client's log: a CI failure is only diagnosable with it.
        void Check(string expected, string? actual)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
                Assert.Fail($"Expected {expected}, got {actual ?? "nothing"}.\n{log}");
        }

        Assert.True(lines.Any(l => (string?)l["kind"] == "done"), log);
        Check("""[{"name":"ada"}]""", Value("here"));
        Check("""{"name":"bob"}""", Value("joining"));
        Check("""{"name":"bob"}""", Value("leaving"));
        Check("\"AuthError\"", Value("denied")); // pusher-js reports the 403 from the authorizer as an AuthError.
        Check("""{"name":"Ada"}""", Value("whisper"));
        Check("""{"id":1}""", Value("public"));
        Check("""{"status":"paid"}""", Value("private"));
        Check("1234/\u00e9", (string?)lines.FirstOrDefault(l => (string?)l["kind"] == "encrypted")?["value"]?["code"]); // decrypted by tweetnacl
        Check("""{"amount":10,"id":"n-1","type":"LaraNet\\Tests\\Broadcasting\\InvoicePaid"}""", Value("notification"));
    }
}
