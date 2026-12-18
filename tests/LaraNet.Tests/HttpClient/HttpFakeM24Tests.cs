using LaraNet.Core.Http.Client;
using LaraNet.Testing.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using FakeHttp = LaraNet.Testing.Fakes.Http;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M24: <c>Http.Fake</c> beyond the recorded cases: callbacks and requests in assertions, <c>fakeSequence</c>, allowed
/// stray requests reaching the network, the failed-request helper, nesting and disposal.
/// </summary>
public sealed class HttpFakeM24Tests
{
    private static (ServiceProvider Services, HttpFactory Http) Build()
    {
        var services = new ServiceCollection().AddHttp().BuildServiceProvider();
        return (services, services.GetRequiredService<HttpFactory>());
    }

    [Fact]
    public async Task A_callback_fake_answers_every_request()
    {
        var (services, http) = Build();
        using var _ = services;
        using var fake = FakeHttp.Fake(services, [new("*", (Func<ClientRequest, object?>)(r => r.Method == "POST" ? FakeHttp.Response(new Dictionary<string, object?> { ["id"] = 7 }, 201) : null))]);
        var created = await http.PostAsync("https://api.test/items", new Dictionary<string, object?> { ["name"] = "x" });
        Assert.Equal(201, created.Status);
        Assert.Equal(7, created["id"]!.GetValue<int>());
        // A null answer falls through to the next stub, and with none, to an empty 200 only when not preventing strays.
        fake.PreventStrayRequests();
        await Assert.ThrowsAsync<StrayRequestException>(() => http.GetAsync("https://api.test/items"));
        fake.AssertSent((request, response) => request.IsJson() && (string?)request["name"] == "x" && response!.Status == 201);
        Assert.Single(fake.Recorded((request, _) => request.Method == "POST"));
    }

    [Fact]
    public async Task Fake_sequence_and_sequence_assertions()
    {
        var (services, http) = Build();
        using var _ = services;
        using var fake = FakeHttp.Fake(services, []);
        fake.FakeSequence("api.test/*").Push("a").PushStatus(500);
        Assert.Equal("a", (await http.GetAsync("https://api.test/1")).Body());
        Assert.Throws<LaraNet.Testing.AssertionFailedException>(() => fake.AssertSequencesAreEmpty());
        Assert.Equal(500, (await http.GetAsync("https://api.test/2")).Status);
        fake.AssertSequencesAreEmpty();
        await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetAsync("https://api.test/3"));
    }

    [Fact]
    public async Task Allowed_stray_requests_reach_the_network()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("real"));
        var (services, http) = Build();
        using var _ = services;
        using var fake = FakeHttp.Fake(services, [new("stubbed.test/*", "stub")]);
        fake.PreventStrayRequests().AllowStrayRequests([server.BaseUrl + "/*"]);
        Assert.Equal("real", (await http.GetAsync(server.Url("/live"))).Body());
        await Assert.ThrowsAsync<StrayRequestException>(() => http.GetAsync("https://elsewhere.test/"));
        Assert.Equal("stub", (await http.GetAsync("https://stubbed.test/x")).Body());
        fake.AllowStrayRequests();
        Assert.False(fake.PreventingStrayRequests());
    }

    [Fact]
    public void Failed_request_builds_a_request_exception()
    {
        var error = FakeHttp.FailedRequest(new Dictionary<string, object?> { ["error"] = "bad" }, 422);
        Assert.Equal(422, error.Response.Status);
        Assert.Equal("HTTP request returned status code 422:\n{\"error\":\"bad\"}\n", error.Message);
    }

    [Fact]
    public async Task A_disposed_fake_stops_answering()
    {
        await using var server = await M24TestServer.StartAsync(context => context.Response.WriteAsync("real"));
        var (services, http) = Build();
        using var _ = services;
        var fake = FakeHttp.Fake(services, [new("*", "fake")]);
        Assert.Equal("fake", (await http.GetAsync(server.Url("/"))).Body());
        fake.Dispose();
        Assert.Equal("real", (await http.GetAsync(server.Url("/"))).Body());
    }

    [Fact]
    public async Task Assertions_see_bodies_headers_and_files()
    {
        var (services, http) = Build();
        using var _ = services;
        using var fake = FakeHttp.Fake(services);
        await http.Request().WithHeaders([new("X-Api", "1")]).Attach("doc", "contents", "a.txt").PostAsync("https://api.test/upload", new Dictionary<string, object?> { ["title"] = "T" });
        fake.AssertSent(r => r.IsMultipart() && r.HasFile("doc", "contents", "a.txt") && r.HasHeader("X-Api", "1") && (string?)r["title"] == "T");
        fake.AssertSentCount(1);
        Assert.Throws<LaraNet.Testing.AssertionFailedException>(() => fake.AssertNothingSent());
    }
}
