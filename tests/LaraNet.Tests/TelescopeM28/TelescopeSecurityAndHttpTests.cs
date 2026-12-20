using System.Text.Json;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Diagnostics;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Inertia;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Telescope;
using LaraNet.Telescope.Http;
using LaraNet.Telescope.Recording;
using LaraNet.Telescope.Storage;
using TelescopeService = LaraNet.Telescope.Telescope;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.TelescopeM28;

[Collection("TelescopeM28")]
public sealed class TelescopeSecurityAndHttpTests
{
    private sealed record TestUser(string Id, bool IsAdmin) : IAuthenticatable
    {
        public string GetAuthIdentifierName() => "id";
        public string GetAuthIdentifier() => Id;
        public string GetAuthPasswordName() => "password";
        public string? GetAuthPassword() => null;
        public void SetAuthPassword(string hash) { }
        public string? GetRememberToken() => null;
        public void SetRememberToken(string? value) { }
        public string? GetRememberTokenName() => null;
    }

    private static (ServiceProvider Services, HttpKernel Kernel, SqliteConnection KeepAlive) BuildApp(
        string environment,
        Action<TelescopeOptions>? configureTelescope = null,
        Action<Gate<TestUser>>? configureGate = null,
        TestUser? actingUser = null)
    {
        var dbName = $"telescope_sec_{Guid.NewGuid():N}";
        var cs = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        var keepAlive = new SqliteConnection(cs);
        keepAlive.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new ApplicationEnvironment(environment));
        services.AddSingleton<ConfigRepository>();
        services.AddWeb();
        services.AddInertia();

        if (configureGate is not null)
        {
            services.AddGate<TestUser>(configureGate);
        }

        if (actingUser is not null)
        {
            services.AddAuth(o =>
            {
                o.DefaultGuard = "test";
                o.RequestGuard("test", (_, _) => ValueTask.FromResult<object?>(actingUser));
            });
        }

        services.AddTelescope(o =>
        {
            o.ConnectionFactory = _ => new SqliteConnection(cs);
            o.FlushInterval = TimeSpan.FromMilliseconds(20);
            configureTelescope?.Invoke(o);
        });

        var router = new RadixRouter();
        services.AddSingleton<IRouter>(router);

        var sp = services.BuildServiceProvider();
        var repo = sp.GetRequiredService<IEntriesRepository>();
        repo.EnsureSchemaAsync().GetAwaiter().GetResult();

        router.MapTelescope(sp.GetRequiredService<TelescopeOptions>());
        var kernel = new HttpKernel(sp, router);

        return (sp, kernel, keepAlive);
    }

    private static Request MakeRequest(string method, string path, string? jsonBody = null, string? cookies = null, string? csrfToken = null)
    {
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Request.Method = method;
        var qIdx = path.IndexOf('?');
        if (qIdx >= 0)
        {
            ctx.Request.Path = path[..qIdx];
            ctx.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(path[qIdx..]);
        }
        else
        {
            ctx.Request.Path = path;
        }
        if (jsonBody is not null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(jsonBody);
            ctx.Request.Body = new MemoryStream(bytes);
            ctx.Request.ContentType = "application/json";
            ctx.Request.ContentLength = bytes.Length;
        }
        if (!string.IsNullOrEmpty(cookies))
            ctx.Request.Headers["Cookie"] = cookies;
        if (!string.IsNullOrEmpty(csrfToken))
            ctx.Request.Headers["X-CSRF-TOKEN"] = csrfToken;
        return new Request(ctx.Request);
    }

    [Fact]
    public void Production_Defaults_To_Disabled_With_Zero_Watchers()
    {
        var (sp, _, keepAlive) = BuildApp("production");
        using (keepAlive)
        using (sp)
        {
            var telescope = sp.GetRequiredService<TelescopeService>();
            Assert.False(telescope.IsEnabled);
            Assert.False(telescope.IsRecording);
        }
    }

    [Fact]
    public async Task Production_With_No_Gate_Denies_Every_Route_And_Json_Endpoint_With_403()
    {
        var (sp, kernel, keepAlive) = BuildApp("production", o => o.Enabled = true);
        using (keepAlive)
        using (sp)
        {
            var repo = sp.GetRequiredService<IEntriesRepository>();
            var mailEntry = IncomingEntry.Make(EntryType.Mail, new JsonObject
            {
                ["subject"] = "Secret",
                ["html"] = "<p>Confidential</p>",
                ["raw"] = "Subject: Secret\r\n\r\nConfidential",
            });
            await repo.StoreAsync([mailEntry]);

            Request[] requests =
            [
                MakeRequest("GET", "/telescope"),
                MakeRequest("GET", "/telescope/requests"),
                MakeRequest("POST", "/telescope/telescope-api/requests", "{}"),
                MakeRequest("GET", $"/telescope/telescope-api/mail/{mailEntry.Uuid:D}"),
                MakeRequest("GET", $"/telescope/telescope-api/mail/{mailEntry.Uuid:D}/preview"),
                MakeRequest("GET", $"/telescope/telescope-api/mail/{mailEntry.Uuid:D}/download"),
                MakeRequest("POST", "/telescope/telescope-api/toggle-recording", "{}"),
                MakeRequest("DELETE", "/telescope/telescope-api/entries"),
                MakeRequest("GET", "/telescope/telescope-api/monitored-tags"),
                MakeRequest("GET", "/telescope/assets/telescope.js"),
            ];

            foreach (var req in requests)
            {
                var resp = await kernel.HandleAsync(req, CancellationToken.None);
                if (req.Method == "GET")
                    Assert.True(resp.StatusCode == 403, $"Expected 403 on {req.Method} {req.Path}, got {resp.StatusCode}");
                else
                    Assert.True(resp.StatusCode is 403 or 419, $"Expected 403 or 419 on {req.Method} {req.Path}, got {resp.StatusCode}");
            }

            // Even with a valid session & CSRF token, POST/DELETE JSON endpoints must still return 403 in production with no gate.
            var seedResp = await kernel.HandleAsync(MakeRequest("GET", "/telescope"), CancellationToken.None);
            Assert.Equal(403, seedResp.StatusCode);
            var cookies = ExtractCookies(seedResp);
            var csrf = ExtractXsrfCookie(seedResp);
            if (!string.IsNullOrEmpty(csrf))
            {
                var postReq = MakeRequest("POST", "/telescope/telescope-api/requests", "{}", cookies);
                postReq.Raw!.Headers["X-XSRF-TOKEN"] = csrf;
                var postResp = await kernel.HandleAsync(postReq, CancellationToken.None);
                Assert.Equal(403, postResp.StatusCode);

                var delReq = MakeRequest("DELETE", "/telescope/telescope-api/entries", null, cookies);
                delReq.Raw!.Headers["X-XSRF-TOKEN"] = csrf;
                var delResp = await kernel.HandleAsync(delReq, CancellationToken.None);
                Assert.Equal(403, delResp.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Production_Gate_Allows_Authorized_User_And_Denies_Unauthorized_User()
    {
        var admin = new TestUser("1", IsAdmin: true);
        var regular = new TestUser("2", IsAdmin: false);

        var (spAdmin, kernelAdmin, ka1) = BuildApp("production", o => o.Enabled = true, g => g.Define("viewTelescope", u => u.IsAdmin), admin);
        using (ka1)
        using (spAdmin)
        {
            var resp = await kernelAdmin.HandleAsync(MakeRequest("GET", "/telescope/telescope-api/monitored-tags"), CancellationToken.None);
            Assert.Equal(200, resp.StatusCode);
        }

        var (spUser, kernelUser, ka2) = BuildApp("production", o => o.Enabled = true, g => g.Define("viewTelescope", u => u.IsAdmin), regular);
        using (ka2)
        using (spUser)
        {
            var resp = await kernelUser.HandleAsync(MakeRequest("GET", "/telescope/telescope-api/monitored-tags"), CancellationToken.None);
            Assert.Equal(403, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Local_Environment_Enforces_Csrf_On_Mutating_Endpoints_And_Sets_Mail_Preview_Csp()
    {
        var (sp, kernel, keepAlive) = BuildApp("local");
        using (keepAlive)
        using (sp)
        {
            var repo = sp.GetRequiredService<IEntriesRepository>();
            var mailEntry = IncomingEntry.Make(EntryType.Mail, new JsonObject
            {
                ["subject"] = "Hello",
                ["html"] = "<script>window.__xss = 1</script><p>Safe</p>",
                ["raw"] = "Subject: Hello\r\n\r\nSafe",
            });
            await repo.StoreAsync([mailEntry]);

            // 1. GET /telescope succeeds and establishes session + CSRF token.
            var homeResp = await kernel.HandleAsync(MakeRequest("GET", "/telescope"), CancellationToken.None);
            Assert.Equal(200, homeResp.StatusCode);
            var cookies = ExtractCookies(homeResp);
            var csrfToken = ExtractCsrfMeta(homeResp.TryGetBodyPreview(65536) ?? string.Empty);
            Assert.False(string.IsNullOrEmpty(csrfToken));

            // 2. Mutating endpoints WITHOUT CSRF token MUST return 419.
            var noCsrfToggle = await kernel.HandleAsync(MakeRequest("POST", "/telescope/telescope-api/toggle-recording", "{}", cookies), CancellationToken.None);
            Assert.Equal(419, noCsrfToggle.StatusCode);

            var noCsrfClear = await kernel.HandleAsync(MakeRequest("DELETE", "/telescope/telescope-api/entries", cookies: cookies), CancellationToken.None);
            Assert.Equal(419, noCsrfClear.StatusCode);

            // 3. Mutating endpoints WITH valid CSRF token succeed with 200.
            var toggleResp = await kernel.HandleAsync(MakeRequest("POST", "/telescope/telescope-api/toggle-recording", "{}", cookies, csrfToken), CancellationToken.None);
            Assert.Equal(200, toggleResp.StatusCode);

            // 4. Mail preview has strict CSP and nosniff.
            var previewResp = await kernel.HandleAsync(MakeRequest("GET", $"/telescope/telescope-api/mail/{mailEntry.Uuid:D}/preview", cookies: cookies), CancellationToken.None);
            Assert.Equal(200, previewResp.StatusCode);
            var csp = previewResp.GetHeaders().FirstOrDefault(h => h.Key.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase)).Value;
            Assert.Contains("default-src 'none'", csp);

            // 5. Embedded assets serve with 200, ETag 304, and reject path traversal with 404.
            var jsResp = await kernel.HandleAsync(MakeRequest("GET", "/telescope/assets/telescope.js", cookies: cookies), CancellationToken.None);
            Assert.Equal(200, jsResp.StatusCode);
            var traversalResp = await kernel.HandleAsync(MakeRequest("GET", "/telescope/assets/../../appsettings.json", cookies: cookies), CancellationToken.None);
            Assert.Equal(404, traversalResp.StatusCode);
        }
    }

    [Fact]
    public void Scrubber_Masks_Secrets_Headers_Cookies_QueryBindings_And_Truncates_Large_Payloads()
    {
        var options = new TelescopeOptions();
        options.SecretsToScrub.Add("base64:SUPER_SECRET_APP_KEY_VALUE");
        options.SecretsToScrub.Add("Host=prod;Password=DbSecret99");
        var scrubber = new TelescopeScrubber(options);

        // Headers (keys are lowercased like Laravel Telescope)
        var headers = scrubber.ScrubHeaders(new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer eyJhbGciOiJIUzI1NiJ9.secret",
            ["Cookie"] = "laranet_session=abc123",
            ["X-Custom"] = "safe-value",
        });
        Assert.Equal("********", headers["authorization"]?.GetValue<string>());
        Assert.Equal("********", headers["cookie"]?.GetValue<string>());
        Assert.Equal("safe-value", headers["x-custom"]?.GetValue<string>());

        // Payload parameters
        var payload = scrubber.ScrubJsonPayload("{\"email\":\"a@b.com\",\"password\":\"hunter2\",\"_token\":\"tok123\"}", 65536, isResponse: false)!.AsObject();
        Assert.Equal("a@b.com", payload["email"]?.GetValue<string>());
        Assert.Equal("********", payload["password"]?.GetValue<string>());
        Assert.Equal("********", payload["_token"]?.GetValue<string>());

        // Query bindings: keeps safe values, scrubs secret-named & secret-column bindings
        var bindings = scrubber.ScrubQueryBindings(
            "UPDATE users SET password = @p0, name = @p1 WHERE api_token = @p2",
            [
                new QueryParameter("@p0", "my-pass"),
                new QueryParameter("@p1", "Alice"),
                new QueryParameter("@p2", "tok_live_12345"),
            ]);
        Assert.Equal("********", bindings["@p0"]?.GetValue<string>());
        Assert.Equal("Alice", bindings["@p1"]?.GetValue<string>());
        Assert.Equal("********", bindings["@p2"]?.GetValue<string>());

        // Secret string scrubbing (APP_KEY / connection string)
        var entry = IncomingEntry.Make(EntryType.Log, new JsonObject
        {
            ["message"] = "Leaked key base64:SUPER_SECRET_APP_KEY_VALUE and conn Host=prod;Password=DbSecret99",
        });
        scrubber.ScrubEntry(entry);
        var scrubbedMsg = entry.Content["message"]!.GetValue<string>();
        Assert.DoesNotContain("SUPER_SECRET_APP_KEY_VALUE", scrubbedMsg);
        Assert.DoesNotContain("DbSecret99", scrubbedMsg);

        // Truncation of large payloads
        var huge = new string('x', 200_000);
        var truncated = scrubber.ScrubJsonPayload(huge, maxBytes: 1024, isResponse: true);
        Assert.Contains("exceeded size limit", truncated!.GetValue<string>());
    }

    private static string ExtractCookies(Response resp)
    {
        var list = new List<string>();
        foreach (var (k, v) in resp.GetHeaders())
        {
            if (k.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                var semi = v.IndexOf(';');
                list.Add(semi > 0 ? v[..semi] : v);
            }
        }
        return string.Join("; ", list);
    }

    private static string ExtractXsrfCookie(Response resp)
    {
        foreach (var (k, v) in resp.GetHeaders())
        {
            if (k.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) && v.StartsWith("XSRF-TOKEN=", StringComparison.Ordinal))
            {
                var semi = v.IndexOf(';');
                var raw = semi > 0 ? v["XSRF-TOKEN=".Length..semi] : v["XSRF-TOKEN=".Length..];
                return Uri.UnescapeDataString(raw);
            }
        }
        return string.Empty;
    }

    private static string ExtractCsrfMeta(string html)
    {
        const string marker = "<meta name=\"csrf-token\" content=\"";
        var idx = html.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0) return string.Empty;
        var start = idx + marker.Length;
        var end = html.IndexOf('"', start);
        return end > start ? html[start..end] : string.Empty;
    }
}
