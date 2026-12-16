extern alias Sample;
using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Hashing;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Auth;

/// <summary>
/// M17 against Laravel 12 in both directions, without PHP at test time. <c>recorded/laravel.json</c> holds what
/// Laravel produced (signed URLs, the remember-cookie password MAC, Sanctum's token checksum) and, in its
/// <c>laranet</c> section, Laravel's verdict on what LaraNet produced (<c>recorded/laranet.json</c>, written by
/// <see cref="RecordLaraNetSide"/> with <c>LARANET_RECORD_M17=1</c>; see <c>run-laravel.sh</c>). The host takes a free port.
/// </summary>
public sealed class LaravelConformanceM17Tests
{
    private const string Root = "http://localhost:8000";
    private const string PreviousKey = "base64:Zm9yIHJvdGF0aW9uIHRlc3RzIG9ubHkgLSBub3QgYSBzZWNyZXQ=";
    private static JsonElement Laravel => HashingM17Tests.Laravel.RootElement;

    private static Application BuildApp() => Application.Configure()
        .WithServices(s =>
        {
            s.AddWeb();
            s.AddAppKey(AuthTestApp.AppKeyValue, PreviousKey);
            s.AddSignedUrls(Root);
        })
        .WithRoutes(r => r.Map(router =>
        {
            // The routes of laravel.php; each answers whether the request's signature is valid, absolute unless
            // X-Relative says otherwise.
            static ValueTask<Response> Check(IServiceProvider services, Request request)
                => ValueTask.FromResult(Response.Text(services.GetRequiredService<UrlSigner>()
                    .HasValidSignature(request, absolute: request.Header("X-Relative") != "1").ToString()));
            router.Get("/unsubscribe/{user}", Check).Name("unsubscribe");
            router.Get("/download", Check).Name("download");
            router.Get("/posts/{post}/comments/{comment}", Check).Name("comments.show");
        }))
        .Build();

    private static (string Name, string? Value)[] Parameters(JsonElement parameters)
        => parameters.EnumerateObject().Select(p => (p.Name, (string?)(p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetRawText() : p.Value.GetString()))).ToArray();

    [Fact]
    public async Task SignedUrls_LaraNetMakesLaravelsExactUrls_AndAgreesOnLaravelsVerdicts()
    {
        await using var app = BuildApp();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        async Task<bool> VerifyAsync(string url, bool absolute)
        {
            var target = absolute ? url[Root.Length..] : url;
            await browser.GetAsync(target, m =>
            {
                m.Headers.Host = "localhost:8000";
                if (!absolute)
                    m.Headers.TryAddWithoutValidation("X-Relative", "1");
            });
            return bool.Parse(browser.LastBody!);
        }

        foreach (var entry in Laravel.GetProperty("signed").EnumerateArray())
        {
            var url = entry.GetProperty("url").GetString()!;
            var absolute = entry.GetProperty("absolute").GetBoolean();
            var expires = entry.GetProperty("expires").ValueKind == JsonValueKind.Number ? DateTimeOffset.FromUnixTimeSeconds(entry.GetProperty("expires").GetInt64()) : (DateTimeOffset?)null;
            var made = signer.SignedRoute(null, entry.GetProperty("route").GetString()!, Parameters(entry.GetProperty("parameters")), expires, absolute);
            Assert.Equal(url, made);
            Assert.True(entry.GetProperty("valid").GetBoolean() == await VerifyAsync(url, absolute), url);
        }

        var previous = Laravel.GetProperty("signedWithPreviousKey");
        Assert.True(previous.GetProperty("valid").GetBoolean());
        Assert.True(await VerifyAsync(previous.GetProperty("url").GetString()!, true));
        // Without the previous key it is rejected: rotation is opt-in through APP_PREVIOUS_KEYS.
        var current = new UrlSigner(app.Services.GetRequiredService<UrlGenerator>(), new AppKey(AuthTestApp.AppKeyValue)) { Root = Root };
        Assert.False(current.HasValidSignature(Request.Create("GET", "/unsubscribe/9")));
    }

    [Fact]
    public void RememberCookiePasswordMac_AndSanctumChecksums_MatchLaravel()
    {
        foreach (var entry in Laravel.GetProperty("passwordHashForCookie").EnumerateArray())
            Assert.Equal(entry.GetProperty("mac").GetString(), SessionGuard.HashPasswordForCookie(entry.GetProperty("passwordHash").GetString(), AuthTestApp.AppKeyValue));
        Assert.Equal(Laravel.GetProperty("passwordHashForCookieWithoutKey").GetString(), SessionGuard.HashPasswordForCookie("$2y$04$abc", null));

        foreach (var entry in Laravel.GetProperty("sanctum").EnumerateArray())
        {
            var entropy = entry.GetProperty("entropy").GetString()!;
            Assert.Equal(entry.GetProperty("crc32b").GetString(), Crc32.HashHex(entropy));
            Assert.Equal(entry.GetProperty("sha256").GetString(), TokenGuard.Sha256(entropy + Crc32.HashHex(entropy)));
        }
    }

    [Fact]
    public void ThePoCsDemoPasswordHash_IsALaravelBcryptHashOfPassword()
    {
        Assert.True(PasswordHashing.Verify("password", Sample::PoC.App.App.Services.SessionAuthors.DemoPasswordHash));
        Assert.False(new HashManager().NeedsRehash(Sample::PoC.App.App.Services.SessionAuthors.DemoPasswordHash)); // cost 12: no rehash on login
    }

    /// <summary>
    /// The reverse direction: Laravel verified what LaraNet produced. The hashes and URLs in <c>laranet.json</c>
    /// are the ones Laravel answered for, and every answer is yes.
    /// </summary>
    [Fact]
    public void LaravelAcceptsLaraNetsHashesSignedUrlsAndMacs()
    {
        var recorded = JsonDocument.Parse(File.ReadAllText(Path.Combine(HashingM17Tests.ConformanceRoot(), "recorded", "laranet.json"))).RootElement;
        Assert.True(Laravel.TryGetProperty("laranet", out var verdicts), "Run conformance/m17-laravel/run-laravel.sh after recording laranet.json.");

        var hashes = recorded.GetProperty("hashes").EnumerateArray().ToList();
        var hashVerdicts = verdicts.GetProperty("hashes").EnumerateArray().ToList();
        Assert.Equal(hashes.Count, hashVerdicts.Count);
        Assert.True(hashes.Count >= 10);
        for (var i = 0; i < hashes.Count; i++)
        {
            var hash = hashes[i].GetProperty("hash").GetString()!;
            Assert.Equal(hash, hashVerdicts[i].GetProperty("hash").GetString());
            Assert.True(hashVerdicts[i].GetProperty("password_verify").GetBoolean(), hash);
            Assert.True(hashVerdicts[i].GetProperty("check").GetBoolean(), hash);
            Assert.True(hashVerdicts[i].GetProperty("wrongPasswordRejected").GetBoolean(), hash);
            // PHP reads the algorithm and costs LaraNet wrote.
            var info = PasswordHashing.GetInfo(hash);
            Assert.Equal(info.AlgoName, hashVerdicts[i].GetProperty("info").GetProperty("algoName").GetString());
            // And LaraNet still verifies its own recorded hash.
            Assert.True(PasswordHashing.Verify(hashes[i].GetProperty("password").GetString()!, hash));
        }

        var signed = recorded.GetProperty("signed").EnumerateArray().ToList();
        var signedVerdicts = verdicts.GetProperty("signed").EnumerateArray().ToList();
        Assert.Equal(signed.Count, signedVerdicts.Count);
        for (var i = 0; i < signed.Count; i++)
        {
            Assert.Equal(signed[i].GetProperty("url").GetString(), signedVerdicts[i].GetProperty("url").GetString());
            Assert.True(signedVerdicts[i].GetProperty("valid").GetBoolean(), signed[i].GetProperty("url").GetString());
        }
        Assert.All(verdicts.GetProperty("passwordHashForCookie").EnumerateArray(), v => Assert.True(v.GetProperty("matches").GetBoolean()));
    }

    /// <summary>Writes <c>recorded/laranet.json</c> when <c>LARANET_RECORD_M17=1</c>; otherwise checks it is well formed.</summary>
    [Fact]
    public async Task RecordLaraNetSide()
    {
        var path = Path.Combine(HashingM17Tests.ConformanceRoot(), "recorded", "laranet.json");
        if (Environment.GetEnvironmentVariable("LARANET_RECORD_M17") != "1")
        {
            Assert.True(File.Exists(path), "Record it: LARANET_RECORD_M17=1 dotnet test --filter RecordLaraNetSide");
            return;
        }

        var passwords = new[] { "password", "", "correct horse battery staple", "pässwörd ✓ \U0001F511", "pa ss" };
        var hashes = new JsonArray();
        void Add(string driver, IHasher hasher, string password) => hashes.Add(new JsonObject { ["driver"] = driver, ["password"] = password, ["hash"] = hasher.Make(password) });
        var defaults = new HashManager();
        foreach (var password in passwords)
        {
            Add("bcrypt", defaults.Driver("bcrypt"), password);
            Add("argon2id", defaults.Driver("argon2id"), password);
        }
        var small = new HashManager(new HashingOptions { BcryptRounds = 4, ArgonMemory = 1024, ArgonTime = 2, ArgonThreads = 2 });
        Add("bcrypt", small.Driver("bcrypt"), "password");
        Add("argon2id", small.Driver("argon2id"), "password");
        Add("argon", small.Driver("argon"), "password");

        await using var app = BuildApp();
        var signer = app.Services.GetRequiredService<UrlSigner>();
        var future = DateTimeOffset.FromUnixTimeSeconds(4102444800);
        var signed = new JsonArray
        {
            new JsonObject { ["url"] = signer.SignedRoute(null, "unsubscribe", ("user", "3")), ["absolute"] = true },
            new JsonObject { ["url"] = signer.SignedRoute(null, "unsubscribe", [("user", "4")], future), ["absolute"] = true },
            new JsonObject { ["url"] = signer.SignedRoute(null, "download", [("z", "last"), ("file", "a b&c=d.pdf"), ("a", "é")]), ["absolute"] = true },
            new JsonObject { ["url"] = signer.SignedRoute(null, "download", [("file", "y")], future, absolute: false), ["absolute"] = false },
            new JsonObject { ["url"] = signer.SignedRoute(null, "comments.show", ("post", "ünï"), ("comment", "9"), ("page", "3")), ["absolute"] = true },
            // The review's m3 cases: '/' and Laravel's $dontEncode characters in a path parameter, integer keys.
            new JsonObject { ["url"] = signer.SignedRoute(null, "unsubscribe", ("user", "a/b@c:d")), ["absolute"] = true },
            new JsonObject { ["url"] = signer.SignedRoute(null, "download", [("5", "five"), ("file", "f/g"), ("0", "zero")], future, absolute: false), ["absolute"] = false },
        };
        var macs = new JsonArray();
        foreach (var hash in hashes.Take(3))
        {
            var value = hash!["hash"]!.GetValue<string>();
            macs.Add(new JsonObject { ["passwordHash"] = value, ["mac"] = SessionGuard.HashPasswordForCookie(value, AuthTestApp.AppKeyValue) });
        }
        var document = new JsonObject { ["hashes"] = hashes, ["signed"] = signed, ["passwordHashForCookie"] = macs };
        await File.WriteAllTextAsync(path, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
    }
}
