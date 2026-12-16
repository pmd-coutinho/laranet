using Xunit;
using System.Net;
using System.Text.Json.Nodes;

namespace LaraNet.Tests.Broadcasting;

public sealed class BroadcastServerProtocolM12Tests
{
    [Fact]
    public async Task Connects_subscribes_and_receives_a_triggered_event()
    {
        await using var server = await TestBroadcastServer.StartAsync();
        await using var client = await server.ConnectAsync();
        var data = JsonNode.Parse((string)client.Established!["data"]!)!;
        Assert.Matches(@"^\d+\.\d+$", (string)data["socket_id"]!);
        Assert.Equal(30, (int)data["activity_timeout"]!);

        await client.SubscribeAsync("orders");
        Assert.Equal("{\"event\":\"pusher_internal:subscription_succeeded\",\"data\":\"{}\",\"channel\":\"orders\"}", await client.ReceiveTextAsync());

        var response = await server.TriggerAsync("orders", "OrderShipped", "{\"id\":1,\"url\":\"http://x/é\"}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{}", await response.Content.ReadAsStringAsync());
        Assert.Equal("""{"event":"OrderShipped","data":"{\"id\":1,\"url\":\"http:\/\/x\/\u00e9\"}","channel":"orders"}""", await client.ReceiveTextAsync());
    }
}
