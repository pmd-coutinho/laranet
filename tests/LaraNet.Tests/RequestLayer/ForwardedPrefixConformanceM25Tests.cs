using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Http.Middleware;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.RequestLayer;

/// <summary>
/// M25 round 3: <c>X-Forwarded-Prefix</c> against Laravel 12 (<c>forwarded_prefix</c> in the recording): the request's
/// base URL, root and URL, a route's and a signed route's URL under it, and whether a signed URL still verifies behind
/// the prefix and not without it.
/// </summary>
public sealed class ForwardedPrefixConformanceM25Tests
{
    // Symfony prepends the first value as it is, so these reach Laravel's URLs; LaraNet does not believe them: a dot
    // segment is removed by a browser (a generated or signed URL would point somewhere else), so the header is ignored
    // as an invalid one is, and every URL is the unprefixed one.
    private static readonly HashSet<string> Ignored = ["dot segments", "encoded dot segments"];

    private static Application App() => Application.Configure()
        .WithServices(static s =>
        {
            s.AddAppKey("base64:BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc=");
            s.AddWeb();
            s.AddSignedUrls();
        })
        .WithRoutes(static r => r.Map(static router =>
        {
            router.Get("/signed/{id}", static (_, _) => ValueTask.FromResult(Response.Text("ok"))).Name("signed.show");
            router.Get("/posts/{id}", static (_, _) => ValueTask.FromResult(Response.Text("ok"))).Name("posts.show");
        }))
        .Build();

    private static async Task<Request> Req(string url, string peer, string? prefix)
    {
        var headers = new Dictionary<string, string>();
        if (prefix is not null)
            headers["X-Forwarded-Prefix"] = prefix;
        var request = M25Http.Create("GET", url, headers, peer);
        await M25Http.Run(new TrustProxies(["10.0.0.1"]), request, static _ => Response.Text("ok"));
        return request;
    }

    private static string? Value(JsonNode? outcome) => outcome!["ok"]!.GetValue<bool>() ? outcome["value"]?.ToJsonString().Trim((char)34) : null;

    [Fact]
    public async Task ThePrefixGivesLaravelsBaseUrlRootAndGeneratedUrls()
    {
        await using var app = App();
        var urls = app.Services.GetRequiredService<UrlGenerator>();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var mismatches = new List<string>();
        var cases = M25Recording.Section("forwarded_prefix").AsArray();
        Assert.True(cases.Count >= 10);
        foreach (var @case in cases)
        {
            var name = @case!["name"]!.GetValue<string>();
            var peer = @case["peer"]!.GetValue<string>();
            var prefix = @case["prefix"]?.GetValue<string>();
            var request = await Req("http://origin.test/posts/1?x=1", peer, prefix);
            var ignored = Ignored.Contains(name);

            void Same(string what, string? laravel, string? laranet)
            {
                if (laravel != laranet)
                    mismatches.Add($"{name}: {what}: Laravel {laravel}, LaraNet {laranet}");
            }

            // What LaraNet believes: Laravel's value, or none for the prefixes it refuses.
            string? Expect(string key) => ignored ? Value(Unprefixed(cases)[key]) : Value(@case[key]);
            Same("base_url", Expect("base_url"), request.BaseUrl());
            Same("root", Expect("root"), request.Root());
            Same("route (absolute)", Expect("route"), urls.AbsoluteRoute(request, "posts.show", ("id", "1")));
            // Laravel's route(..., absolute: false) leaves the root out ("/posts/1"); LaraNet's request overload keeps the
            // base path, the form a browser can follow behind the prefix (documented difference).
            Same("route (path)", Value(Unprefixed(cases)["route_relative"]) is { } plain ? Expect("base_url") + plain : null, urls.Route(request, "posts.show", ("id", "1")));
            Same("to", Expect("to"), request.Root() + UrlGenerator.Url(request, "/x/y")[request.BaseUrl().Length..]);

            var signed = signer.SignedRoute(request, "signed.show", ("id", "1"));
            var laravelSigned = Expect("signed")!;
            Same("signed url", laravelSigned[..laravelSigned.IndexOf("?signature=", StringComparison.Ordinal)], signed[..signed.IndexOf("?signature=", StringComparison.Ordinal)]);

            // The follow-up reaches the application without the prefix, in the path.
            var query = new Uri(signed).Query;
            var follow = await Req("http://origin.test/signed/1" + query, peer, prefix);
            var without = await Req("http://origin.test/signed/1" + query, peer, null);
            var expectedWith = ignored ? Value(Unprefixed(cases)["signed_follows_with_prefix"]) : Value(@case["signed_follows_with_prefix"]);
            var expectedWithout = ignored ? Value(Unprefixed(cases)["signed_follows_without_prefix"]) : Value(@case["signed_follows_without_prefix"]);
            Same("signed, with the prefix", expectedWith, signer.HasValidSignature(follow) ? "true" : "false");
            Same("signed, without the prefix", expectedWithout, signer.HasValidSignature(without) ? "true" : "false");
        }
        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static JsonNode Unprefixed(JsonArray cases) => cases.First(static c => c!["name"]!.GetValue<string>() == "no header")!;
}
