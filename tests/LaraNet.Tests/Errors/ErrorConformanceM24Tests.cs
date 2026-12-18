using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Queue;
using LaraNet.Core.Views;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Errors;

/// <summary>
/// M24: errors against Laravel 12's handler (recorded): the JSON body and status of each exception without debug, the
/// keys with debug, <c>abort()</c>'s exceptions, and Blade's <c>e()</c> over a 400-string corpus.
/// </summary>
public sealed class ErrorConformanceM24Tests
{
    private static JsonNode Errors => M24Recording.Section("errors");

    private static Exception Caught(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            return error;
        }
        throw new InvalidOperationException("Nothing was thrown.");
    }

    // The recording's exceptions, made the LaraNet way.
    private static readonly Dictionary<string, Func<Exception>> Exceptions = new()
    {
        ["runtime"] = () => new InvalidOperationException("Secret database password in message"),
        ["abort_404"] = () => Caught(() => ErrorHelpers.Abort(404)),
        ["abort_404_message"] = () => Caught(() => ErrorHelpers.Abort(404, "Missing thing.")),
        ["abort_403"] = () => Caught(() => ErrorHelpers.Abort(403)),
        ["abort_418_headers"] = () => Caught(() => ErrorHelpers.Abort(418, "Teapot.", new Dictionary<string, string> { ["X-Tea"] = "yes" })),
        ["abort_500"] = () => Caught(() => ErrorHelpers.Abort(500, "Abort message.")),
        ["abort_503"] = () => Caught(() => ErrorHelpers.Abort(503)),
        ["model_not_found"] = () => new ModelNotFoundException("App\\Models\\Post", "5"),
        ["authorization"] = () => new AuthorizationException("Not yours."),
        ["authorization_default"] = () => new AuthorizationException(),
        ["authorization_status"] = () => new AuthorizationException("Hidden.").WithStatus(404),
        ["authorization_status_no_message"] = () => new AuthorizationException().WithStatus(404),
    };

    private static ServiceProvider Services(bool debug, string environment = "local")
    {
        var services = new ServiceCollection();
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["debug"] = debug } }));
        services.AddSingleton(new ApplicationEnvironment(environment));
        services.AddExceptionHandling();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Every_recorded_exception_is_mirrored()
    {
        Assert.Equal(Errors["json"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal), Exceptions.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(Errors["json_debug"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal), Exceptions.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Json_without_debug_matches_laravel()
    {
        await using var services = Services(debug: false);
        var handler = ExceptionHandler.For(services);
        foreach (var (name, expected) in Errors["json"]!.AsObject())
        {
            var response = await handler.RenderAsync(M24Http.JsonRequest(services), Exceptions[name]());
            Assert.True(expected!["status"]!.GetValue<int>() == response.StatusCode, name);
            Assert.Equal(expected["body"]!.GetValue<string>(), await M24Http.BodyAsync(response));
            var headers = await M24Http.HeadersAsync(response);
            Assert.True(expected["x_tea"]?.GetValue<string>() == (headers.TryGetValue("X-Tea", out var tea) ? tea.ToString() : null), name);
        }
    }

    [Fact]
    public async Task Json_with_debug_has_laravels_keys()
    {
        await using var services = Services(debug: true);
        var handler = ExceptionHandler.For(services);
        foreach (var (name, expected) in Errors["json_debug"]!.AsObject())
        {
            Exception exception;
            try
            {
                throw Exceptions[name]();
            }
            catch (Exception thrown)
            {
                exception = thrown; // a stack trace, as in PHP
            }
            var response = await handler.RenderAsync(M24Http.JsonRequest(services), exception);
            Assert.True(expected!["status"]!.GetValue<int>() == response.StatusCode, name);
            var body = JsonNode.Parse(await M24Http.BodyAsync(response))!.AsObject();
            Assert.Equal(expected["keys"]!.AsArray().Select(k => k!.GetValue<string>()), body.Select(p => p.Key));
            Assert.Equal(expected["message"]!.GetValue<string>(), body["message"]!.GetValue<string>());
            // Laravel's frames also carry "type" ("->" or "::"), which has no .NET meaning: LaraNet's carry file, line,
            // function and class (documented in docs/parity/errors.md).
            if (body["trace"]!.AsArray().FirstOrDefault() is JsonObject frame)
                Assert.Equal(["file", "line", "function", "class"], frame.Select(p => p.Key));
        }
    }

    [Fact]
    public async Task Debug_is_ignored_outside_development_environments()
    {
        foreach (var environment in new[] { "production", "staging", "prod" })
        {
            await using var services = Services(debug: true, environment);
            var response = await ExceptionHandler.For(services).RenderAsync(M24Http.JsonRequest(services), Exceptions["runtime"]());
            Assert.Equal("{\n    \"message\": \"Server Error\"\n}", await M24Http.BodyAsync(response));
            var html = await ExceptionHandler.For(services).RenderAsync(M24Http.HtmlRequest(services), Exceptions["runtime"](), html: true);
            Assert.DoesNotContain("Secret database password", await M24Http.BodyAsync(html), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Abort_throws_what_laravel_throws()
    {
        foreach (var item in Errors["abort"]!.AsArray())
        {
            var code = item!["code"]!.GetValue<int>();
            var message = item["message"]!.GetValue<string>();
            var error = Caught(() => ErrorHelpers.Abort(code, message));
            var expectedClass = item["class"]!.GetValue<string>();
            Assert.True(expectedClass == error.GetType().Name, $"abort({code}): {error.GetType().Name}");
            Assert.Equal(item["status"]!.GetValue<int>(), ((HttpException)error).StatusCode);
            Assert.Equal(item["exception_message"]!.GetValue<string>(), error.Message);
        }
    }

    [Fact]
    public void E_matches_laravel_over_the_corpus()
    {
        var corpus = M24Recording.Laravel["escape"]!.AsArray();
        Assert.Equal(400, corpus.Count);
        foreach (var item in corpus)
        {
            var input = item!["input"]!.GetValue<string>();
            var expected = item["output"]!.GetValue<string>();
            Assert.Equal(expected, Html.E(input));
            Assert.Equal(expected, Write(input));
        }
    }

    [Fact]
    public void E_substitutes_lone_surrogates_as_ent_substitute_does()
    {
        // PHP sees invalid UTF-8 and ENT_SUBSTITUTE writes U+FFFD; .NET strings hold the lone surrogate, which the writer
        // encodes as U+FFFD.
        Assert.Equal("a�b&amp;", Write("a\uD800b&"));
        Assert.Equal("�&#039;", Write("\uDC00'"));
    }

    private static string Write(string value)
    {
        var output = new ArrayBufferWriter<byte>();
        using var context = new ViewContext(output);
        context.Writer.Write(value);
        context.Complete();
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }
}
