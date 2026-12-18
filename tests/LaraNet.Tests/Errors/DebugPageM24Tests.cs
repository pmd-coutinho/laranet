using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Configuration;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Errors;

/// <summary>
/// M24: the debug page and debug JSON. Shown only when <c>app.debug</c> is on in a development environment; every value
/// encoded; secret headers masked; the body and query never shown; the values of secret-named environment variables
/// scrubbed wherever they appear (Laravel's Whoops <c>debug_hide</c>, stricter).
/// </summary>
public sealed class DebugPageM24Tests
{
    private static ServiceProvider Services(bool debug, string environment)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["debug"] = debug } }));
        services.AddSingleton(new ApplicationEnvironment(environment));
        services.AddExceptionHandling();
        return services.BuildServiceProvider();
    }

    private static Request BrowserRequest(IServiceProvider services)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/orders";
        context.Request.QueryString = new QueryString("?card=4111111111111111");
        context.Request.Headers.Accept = "text/html";
        context.Request.Headers.Authorization = "Bearer top-secret-token";
        context.Request.Headers.Cookie = "laravel_session=session-cookie-value";
        context.Request.Headers["X-Api-Key"] = "api-key-value";
        context.Request.Headers["X-Trace"] = "<script>alert(1)</script>";
        context.Request.Body = new MemoryStream("password=body-secret"u8.ToArray());
        var request = new Request(context.Request) { Services = services };
        return request;
    }

    private static Exception Thrown(string message)
    {
        try
        {
            throw new InvalidOperationException(message, new ArgumentException("inner <b>cause</b>"));
        }
        catch (Exception error)
        {
            return error;
        }
    }

    [Fact]
    public void Debug_needs_app_debug_and_a_development_environment()
    {
        using (var on = Services(true, "local"))
            Assert.True(ExceptionHandler.IsDebug(on));
        using (var testing = Services(true, "testing"))
            Assert.True(ExceptionHandler.IsDebug(testing));
        using (var off = Services(false, "local"))
            Assert.False(ExceptionHandler.IsDebug(off));
        using (var production = Services(true, "production"))
            Assert.False(ExceptionHandler.IsDebug(production));
        using (var staging = Services(true, "staging"))
            Assert.False(ExceptionHandler.IsDebug(staging));
        using (var none = new ServiceCollection().BuildServiceProvider())
            Assert.False(ExceptionHandler.IsDebug(none));
    }

    [Fact]
    public async Task The_page_escapes_everything_and_hides_secrets()
    {
        const string variable = "M24_DEBUG_TEST_SECRET_KEY";
        const string secret = "m24-env-secret-value-9f8e7d";
        Environment.SetEnvironmentVariable(variable, secret);
        try
        {
            await using var services = Services(true, "local");
            var error = Thrown($"<img src=x onerror=alert(1)> failed with {secret}");
            var response = await ExceptionHandler.For(services).RenderAsync(BrowserRequest(services), error, html: true);
            Assert.Equal(500, response.StatusCode);
            var html = await M24Http.BodyAsync(response);
            Assert.Contains("System.InvalidOperationException", html, StringComparison.Ordinal);
            Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
            Assert.Contains("inner &lt;b&gt;cause&lt;/b&gt;", html, StringComparison.Ordinal);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
            foreach (var hidden in new[] { secret, "top-secret-token", "session-cookie-value", "api-key-value", "4111111111111111", "body-secret" })
                Assert.DoesNotContain(hidden, html, StringComparison.Ordinal);
            Assert.Contains("noindex", html, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task The_json_scrubs_secrets()
    {
        const string variable = "M24_DEBUG_TEST_DB_PASSWORD";
        const string secret = "m24-db-password-1a2b3c";
        Environment.SetEnvironmentVariable(variable, secret);
        try
        {
            await using var services = Services(true, "local");
            var response = await ExceptionHandler.For(services).RenderAsync(M24Http.JsonRequest(services), Thrown("connect failed: " + secret));
            var body = await M24Http.BodyAsync(response);
            Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            var json = JsonNode.Parse(body)!;
            Assert.Equal("connect failed: ********", json["message"]!.GetValue<string>());
            Assert.Equal("System.InvalidOperationException", json["exception"]!.GetValue<string>());
            Assert.NotEmpty(json["trace"]!.AsArray());
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task Production_never_shows_the_page()
    {
        await using var services = Services(true, "production");
        var response = await ExceptionHandler.For(services).RenderAsync(BrowserRequest(services), Thrown("internal detail"), html: true);
        var html = await M24Http.BodyAsync(response);
        Assert.Equal(500, response.StatusCode);
        Assert.DoesNotContain("internal detail", html, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Http_exceptions_keep_their_page_in_debug()
    {
        await using var services = Services(true, "local");
        var response = await ExceptionHandler.For(services).RenderAsync(BrowserRequest(services), new HttpException(404, "Missing."), html: true);
        Assert.Equal(404, response.StatusCode);
        Assert.DoesNotContain("Debug mode", await M24Http.BodyAsync(response), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("APP_KEY", true)]
    [InlineData("DB_PASSWORD", true)]
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("STRIPE_TOKEN", true)]
    [InlineData("DATABASE_URL_DSN", true)]
    [InlineData("ConnectionStrings__Default", true)]
    [InlineData("MAIL_PASS", true)]
    [InlineData("APP_NAME", false)]
    [InlineData("PATH", false)]
    public void Secret_variable_names(string name, bool secret) => Assert.Equal(secret, DebugPageSecrets.IsSecretVariable(name));

    [Theory]
    [InlineData("Authorization", true)]
    [InlineData("Cookie", true)]
    [InlineData("X-XSRF-TOKEN", true)]
    [InlineData("X-Api-Key", true)]
    [InlineData("X-Amz-Signature", true)]
    [InlineData("Accept", false)]
    [InlineData("User-Agent", false)]
    public void Secret_header_names(string name, bool secret) => Assert.Equal(secret, DebugPageSecrets.IsSecretHeader(name));
}

/// <summary>The debug page's internal name checks, for the theories above.</summary>
internal static class DebugPageSecrets
{
    public static bool IsSecretVariable(string name) => DebugPage.IsSecretVariable(name);

    public static bool IsSecretHeader(string name) => DebugPage.IsSecretHeader(name);
}
