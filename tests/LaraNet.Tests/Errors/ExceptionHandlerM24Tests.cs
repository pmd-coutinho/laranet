using System.Text;
using LaraNet.Core.Configuration;
using LaraNet.Core.Exceptions;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using LaraNet.Tests.Database;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LaraNet.Tests.Errors;

public sealed class M24PaymentFailed(string message) : Exception(message), IExceptionContext
{
    public IReadOnlyDictionary<string, object?> Context() => new Dictionary<string, object?> { ["order"] = 42 };
}

public sealed class M24SelfReporting : Exception, IReportableException, IRenderableException
{
    public int Reports;

    public bool Report()
    {
        Reports++;
        return true;
    }

    public Response? Render(Request request) => Response.Text("rendered by the exception", 409);
}

public sealed class M24Quiet : Exception, IShouldntReport;

/// <summary>
/// M24: the <c>withExceptions</c> registry (report, render, respond, dontReport, throttle, context, level, map), the
/// helpers (<c>abort</c>, <c>report</c>, <c>rescue</c>), the kernel's use of the handler and per-status error views.
/// </summary>
public sealed class ExceptionHandlerM24Tests
{
    private static (ServiceProvider Services, FixLogs Logs) Build(Action<Exceptions> configure, bool debug = false)
    {
        var logs = new FixLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        services.AddSingleton(new ConfigRepository(new Dictionary<string, object?> { ["app"] = new ConfigTree { ["debug"] = debug } }));
        services.AddSingleton(new ApplicationEnvironment("local"));
        services.AddExceptionHandling(configure);
        return (services.BuildServiceProvider(), logs);
    }

    private static async Task<(int Status, string Body, IHeaderDictionary Headers)> SendAsync(IServiceProvider services, IRouter router, string path, string accept = "application/json")
    {
        var kernel = new HttpKernel(services, router);
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = path;
        context.Request.Headers.Accept = accept;
        context.Response.Body = new MemoryStream();
        await kernel.HandleAsync(new Request(context.Request), default, context.Response);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()), context.Response.Headers);
    }

    private static ValidationException Invalid()
    {
        using var json = System.Text.Json.JsonDocument.Parse("{}");
        return new ValidationException(Validator.Make(ValidationArray.FromJson(json.RootElement), new RuleSet { ["title"] = "required" }));
    }

    private static RadixRouter Throwing(Func<Exception> make)
    {
        var router = new RadixRouter();
        router.Get("/boom", (_, _) => throw make());
        return router;
    }

    [Fact]
    public async Task The_kernel_renders_laravels_server_error_and_reports_with_a_correlation_id()
    {
        var (services, logs) = Build(_ => { });
        await using var _ = services;
        var (status, body, headers) = await SendAsync(services, Throwing(() => new InvalidOperationException("db password hunter2")), "/boom");
        Assert.Equal(500, status);
        Assert.Equal("{\n    \"message\": \"Server Error\"\n}", body);
        var id = headers["X-Correlation-Id"].ToString();
        Assert.False(string.IsNullOrEmpty(id));
        Assert.Contains(logs.Lines, line => line.StartsWith("Error:", StringComparison.Ordinal) && line.Contains(id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Http_exceptions_are_not_reported()
    {
        var (services, logs) = Build(_ => { });
        await using var _ = services;
        var (status, body, headers) = await SendAsync(services, Throwing(() => new HttpException(429, "Slow down.")), "/boom");
        Assert.Equal((429, "{\n    \"message\": \"Slow down.\"\n}"), (status, body));
        Assert.False(headers.ContainsKey("X-Correlation-Id"));
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task Report_callbacks_run_and_can_stop_logging()
    {
        var seen = new List<string>();
        var (services, logs) = Build(e =>
        {
            e.Report<M24PaymentFailed>(error => seen.Add("payment: " + error.Message));
            e.Report<InvalidOperationException>(error => { seen.Add("stopped"); }).Stop();
            e.Report<ArgumentException>(error => false);
        });
        await using var _ = services;
        var handler = ExceptionHandler.For(services);
        handler.Report(new M24PaymentFailed("card declined"), services);
        handler.Report(new InvalidOperationException("x"), services);
        handler.Report(new ArgumentException("y"), services);
        Assert.Equal(["payment: card declined", "stopped"], seen);
        Assert.Single(logs.Lines);
        Assert.Contains("card declined", logs.Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Dont_report_and_stop_ignoring()
    {
        var (services, _) = Build(e => e.DontReport<TimeoutException>().DontReportWhen(error => error.Message == "noise").StopIgnoring<HttpException>());
        using var __ = services;
        var handler = ExceptionHandler.For(services);
        Assert.False(handler.ShouldReport(new TimeoutException()));
        Assert.False(handler.ShouldReport(new Exception("noise")));
        Assert.False(handler.ShouldReport(new M24Quiet()));
        Assert.True(handler.ShouldReport(new HttpException(500)));
        Assert.False(handler.ShouldReport(Invalid()));
        Assert.True(handler.ShouldReport(new Exception("signal")));
    }

    [Fact]
    public void Dont_report_duplicates()
    {
        var (services, logs) = Build(e => e.DontReportDuplicates());
        using var _ = services;
        var handler = ExceptionHandler.For(services);
        var error = new InvalidOperationException("once");
        handler.Report(error, services);
        handler.Report(error, services);
        handler.Report(new InvalidOperationException("once"), services);
        Assert.Equal(2, logs.Lines.Count);
    }

    [Fact]
    public void Throttle_limits_reports()
    {
        var (services, logs) = Build(e => e
            .Throttle<InvalidOperationException>(error => ExceptionThrottle.PerMinute(2))
            .Throttle<ArgumentException>(error => ExceptionThrottle.Odds(0, 1))
            .Throttle<TimeoutException>(error => throw new Exception("broken throttle")));
        using var _ = services;
        var handler = ExceptionHandler.For(services);
        for (var i = 0; i < 5; i++)
            handler.Report(new InvalidOperationException("flood"), services);
        Assert.Equal(2, logs.Lines.Count);
        handler.Report(new ArgumentException("never"), services);
        Assert.Equal(2, logs.Lines.Count);
        // A throttle callback that throws does not stop the report.
        handler.Report(new TimeoutException("still reported"), services);
        Assert.Equal(3, logs.Lines.Count);
    }

    [Fact]
    public void Level_context_and_map()
    {
        var scopes = new List<object?>();
        var (services, logs) = Build(e => e
            .Level<TimeoutException>(LogLevel.Warning)
            .Map<KeyNotFoundException>(error => new InvalidOperationException("mapped: " + error.Message)));
        using var _ = services;
        var handler = ExceptionHandler.For(services);
        handler.Report(new TimeoutException("slow"), services);
        handler.Report(new KeyNotFoundException("k"), services);
        Assert.StartsWith("Warning:", logs.Lines[0], StringComparison.Ordinal);
        Assert.Contains("mapped: k", logs.Lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Render_and_respond_callbacks()
    {
        var (services, _) = Build(e => e
            .Render<M24PaymentFailed>((error, request) => Response.Json(new System.Text.Json.Nodes.JsonObject { ["payment"] = error.Message }, 402))
            .Render<InvalidOperationException>((error, request) => null)
            .Respond((response, error, request) => response.WithHeader("X-Handled", response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        await using var _ = services;
        var paid = await SendAsync(services, Throwing(() => new M24PaymentFailed("declined")), "/boom");
        Assert.Equal((402, "{\"payment\":\"declined\"}"), (paid.Status, paid.Body));
        Assert.Equal("402", paid.Headers["X-Handled"].ToString());
        // A render callback returning null falls through to the default.
        var other = await SendAsync(services, Throwing(() => new InvalidOperationException("x")), "/boom");
        Assert.Equal(500, other.Status);
        Assert.Equal("500", other.Headers["X-Handled"].ToString());
        // An exception that renders itself.
        var own = await SendAsync(services, Throwing(() => new M24SelfReporting()), "/boom");
        Assert.Equal((409, "rendered by the exception"), (own.Status, own.Body));
    }

    [Fact]
    public void Self_reporting_exceptions_skip_the_log()
    {
        var (services, logs) = Build(_ => { });
        using var _ = services;
        var error = new M24SelfReporting();
        ExceptionHandler.For(services).Report(error, services);
        Assert.Equal(1, error.Reports);
        Assert.Empty(logs.Lines);
    }

    [Fact]
    public async Task Abort_with_a_response_and_conditions()
    {
        var (services, _) = Build(_ => { });
        await using var __ = services;
        var router = new RadixRouter();
        router.Get("/response", (_, _) =>
        {
            ErrorHelpers.Abort(Response.Text("custom", 451));
            return default;
        });
        router.Get("/if", (_, _) =>
        {
            ErrorHelpers.AbortIf(true, 403, "No.");
            return default;
        });
        router.Get("/unless", (_, _) =>
        {
            ErrorHelpers.AbortUnless(true, 403);
            return ValueTask.FromResult(Response.Text("fine"));
        });
        Assert.Equal((451, "custom"), (await SendAsync(services, router, "/response")) is var r ? (r.Status, r.Body) : default);
        Assert.Equal((403, "{\n    \"message\": \"No.\"\n}"), (await SendAsync(services, router, "/if")) is var i ? (i.Status, i.Body) : default);
        Assert.Equal((200, "fine"), (await SendAsync(services, router, "/unless")) is var u ? (u.Status, u.Body) : default);
    }

    [Fact]
    public void Rescue_returns_the_fallback_and_reports()
    {
        var (services, logs) = Build(_ => { });
        using var _ = services;
        var request = M24Http.JsonRequest(services);
        Assert.Equal(7, request.Rescue<int>(() => throw new InvalidOperationException("rescued"), 7));
        Assert.Single(logs.Lines);
        Assert.Equal(8, request.Rescue<int>(() => throw new InvalidOperationException("quiet"), 8, report: false));
        Assert.Single(logs.Lines);
        Assert.Equal(3, request.Rescue(() => 3, 0));
        Assert.Equal("fallback: x", ErrorHelpers.Rescue<string>(() => throw new Exception("x"), error => "fallback: " + error.Message, error => false));
    }

    [Fact]
    public async Task Validation_exceptions_render_422()
    {
        var (services, _) = Build(_ => { });
        await using var __ = services;
        var (status, body, _) = await SendAsync(services, Throwing(Invalid), "/boom");
        Assert.Equal(422, status);
        Assert.Contains("title", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Should_render_json_when()
    {
        var (services, _) = Build(e => e.ShouldRenderJsonWhen((request, error) => request.Path.StartsWith("/api", StringComparison.Ordinal)));
        await using var __ = services;
        var handler = ExceptionHandler.For(services);
        var request = M24Http.HtmlRequest(services, "/api/x");
        var response = await handler.HandleAsync(request, new HttpException(404, "Nope."), web: true, logger: null, "{CorrelationId}");
        Assert.Equal("{\n    \"message\": \"Nope.\"\n}", await M24Http.BodyAsync(response));
    }

    [Fact]
    public async Task Per_status_error_views_replace_the_default_page()
    {
        var (services, _) = Build(_ => { });
        await using var __ = services;
        var handler = ExceptionHandler.For(services);
        var page = await handler.RenderAsync(M24Http.HtmlRequest(services), new HttpException(418, "<b>short</b>"), html: true);
        Assert.Equal(418, page.StatusCode);
        var body = await M24Http.BodyAsync(page);
        Assert.Contains("Teapot view 418", body, StringComparison.Ordinal);
        Assert.True(ErrorViews.Has(418));
        // errors.{N}xx: the class view when there is no exact one (a status class no other test uses).
        ErrorViews.Register("errors.6xx", model => ErrorViews.Create(model with { StatusCode = 418 })!);
        Assert.True(ErrorViews.Has(650));
        Assert.NotNull(ErrorViews.Create(ErrorPage.For(650, null)));
        Assert.False(ErrorViews.Has(799));
    }
}
