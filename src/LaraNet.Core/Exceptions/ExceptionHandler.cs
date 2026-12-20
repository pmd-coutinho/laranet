using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using LaraNet.Core.Auth;
using LaraNet.Core.Configuration;
using LaraNet.Core.Events;
using LaraNet.Core.Http;
using LaraNet.Core.Queue;
using LaraNet.Core.Validation;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Exceptions;

/// <summary>An exception with its own <c>report()</c> (Laravel): return true when it reported itself, so it is not logged.</summary>
public interface IReportableException
{
    /// <summary>Reports the exception. True stops the handler (no callbacks, no log); false lets it go on.</summary>
    bool Report();
}

/// <summary>An exception with its own <c>render($request)</c> (Laravel): a response, or null to let the handler render it.</summary>
public interface IRenderableException
{
    /// <summary>The response for the exception, or null.</summary>
    Response? Render(Request request);
}

/// <summary>An exception with its own <c>context()</c> (Laravel): values added to its log entry.</summary>
public interface IExceptionContext
{
    /// <summary>The values to log with the exception.</summary>
    IReadOnlyDictionary<string, object?> Context();
}

/// <summary>Laravel's <c>ShouldntReport</c>: an exception that is never reported.</summary>
public interface IShouldntReport;

/// <summary>
/// Laravel's <c>Limit</c> and <c>Lottery</c> for <see cref="Exceptions.Throttle{TException}"/>: how often an exception
/// is reported. A limit counts per process, in a fixed window from its first report.
/// </summary>
public sealed class ExceptionThrottle
{
    private ExceptionThrottle(int maxAttempts, int decaySeconds, int chances, int outOf, string? key)
    {
        MaxAttempts = maxAttempts;
        DecaySeconds = decaySeconds;
        Chances = chances;
        OutOf = outOf;
        Key = key;
    }

    internal int MaxAttempts { get; }
    internal int DecaySeconds { get; }
    internal int Chances { get; }
    internal int OutOf { get; }
    internal string? Key { get; }
    internal bool IsLottery => OutOf > 0;
    internal bool IsUnlimited => !IsLottery && MaxAttempts == int.MaxValue;

    /// <summary><c>Limit::none()</c>: every exception is reported.</summary>
    public static ExceptionThrottle None { get; } = new(int.MaxValue, 0, 0, 0, null);

    /// <summary><c>Limit::perSecond($n)</c>.</summary>
    public static ExceptionThrottle PerSecond(int maxAttempts, int decaySeconds = 1) => Limit(maxAttempts, decaySeconds);

    /// <summary><c>Limit::perMinute($n)</c>.</summary>
    public static ExceptionThrottle PerMinute(int maxAttempts) => Limit(maxAttempts, 60);

    /// <summary><c>Limit::perMinutes($decay, $n)</c>.</summary>
    public static ExceptionThrottle PerMinutes(int decayMinutes, int maxAttempts) => Limit(maxAttempts, decayMinutes * 60);

    /// <summary><c>Limit::perHour($n)</c>.</summary>
    public static ExceptionThrottle PerHour(int maxAttempts, int decayHours = 1) => Limit(maxAttempts, decayHours * 3600);

    /// <summary><c>Limit::perDay($n)</c>.</summary>
    public static ExceptionThrottle PerDay(int maxAttempts, int decayDays = 1) => Limit(maxAttempts, decayDays * 86400);

    /// <summary><c>Lottery::odds($chances, $outOf)</c>: each exception is reported with that probability.</summary>
    public static ExceptionThrottle Odds(int chances, int outOf)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(chances);
        ArgumentOutOfRangeException.ThrowIfLessThan(outOf, 1);
        return new ExceptionThrottle(0, 0, chances, outOf, null);
    }

    /// <summary><c>-&gt;by($key)</c>: the limit's key, instead of the exception's type.</summary>
    public ExceptionThrottle By(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return new ExceptionThrottle(MaxAttempts, DecaySeconds, Chances, OutOf, key);
    }

    private static ExceptionThrottle Limit(int maxAttempts, int decaySeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxAttempts);
        ArgumentOutOfRangeException.ThrowIfLessThan(decaySeconds, 1);
        return new ExceptionThrottle(maxAttempts, decaySeconds, 0, 0, null);
    }
}

/// <summary>A report callback (Laravel's <c>ReportableHandler</c>).</summary>
public sealed class ReportCallback
{
    private readonly Func<Exception, bool> _handles;
    private readonly Func<Exception, bool> _callback;
    private bool _stop;

    internal ReportCallback(Func<Exception, bool> handles, Func<Exception, bool> callback)
    {
        _handles = handles;
        _callback = callback;
    }

    /// <summary>Laravel's <c>-&gt;stop()</c>: after this callback, the exception is not logged.</summary>
    public ReportCallback Stop()
    {
        _stop = true;
        return this;
    }

    internal bool Handles(Exception exception) => _handles(exception);

    // False stops the report, as ReportableHandler::__invoke returns false for a false result or after stop().
    internal bool Invoke(Exception exception) => _callback(exception) && !_stop;
}

/// <summary>
/// Laravel's <c>Illuminate\Foundation\Configuration\Exceptions</c>: what <c>withExceptions</c> configures. Exceptions
/// match a callback by type with <c>is</c>, as Laravel matches the closure's first parameter type.
/// </summary>
public sealed class Exceptions
{
    internal readonly List<ReportCallback> ReportCallbacks = [];
    internal readonly List<Func<Exception, Request, Response?>> RenderCallbacks = [];
    internal readonly List<Func<Response, Exception, Request, Response>> RespondCallbacks = [];
    internal readonly List<(Type Type, Func<Exception, bool> Test)> DontReportTypes = InternalDontReport();
    internal readonly List<Func<Exception, bool>> DontReportCallbacks = [];
    internal readonly List<Func<Exception, ExceptionThrottle?>> ThrottleCallbacks = [];
    internal readonly List<Func<Exception, IReadOnlyDictionary<string, object?>>> ContextCallbacks = [];
    internal readonly List<(Func<Exception, bool> Test, LogLevel Level)> Levels = [];
    internal readonly List<Func<Exception, Exception?>> Maps = [];
    internal Func<Request, Exception, bool>? RenderJsonWhen;
    internal bool WithoutDuplicates;

    // Laravel's $internalDontReport, with LaraNet's types for the same failures.
    private static List<(Type, Func<Exception, bool>)> InternalDontReport() =>
    [
        (typeof(AuthorizationException), static e => e is AuthorizationException),
        // Symfony's HttpException: LaraNet's HttpException and every other exception with an HTTP status. One entry, so
        // StopIgnoring<HttpException>() reports them all.
        (typeof(HttpException), static e => e is IHttpStatusException),
        (typeof(HttpResponseException), static e => e is HttpResponseException),
        (typeof(ModelNotFoundException), static e => e is ModelNotFoundException),
        (typeof(ValidationException), static e => e is ValidationException),
    ];

    /// <summary>Laravel's <c>report(fn (X $e) =&gt; ...)</c>: runs for every reported <typeparamref name="TException"/>; then it is logged.</summary>
    public ReportCallback Report<TException>(Action<TException> callback) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(callback);
        var handler = new ReportCallback(static e => e is TException, e => { callback((TException)e); return true; });
        ReportCallbacks.Add(handler);
        return handler;
    }

    /// <summary>A report callback that returns false to stop the report (no log), as a Laravel callback returning <c>false</c>.</summary>
    public ReportCallback Report<TException>(Func<TException, bool> callback) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(callback);
        var handler = new ReportCallback(static e => e is TException, e => callback((TException)e));
        ReportCallbacks.Add(handler);
        return handler;
    }

    /// <summary>Laravel's <c>render(fn (X $e, Request $request) =&gt; ...)</c>: a response, or null to fall through.</summary>
    public Exceptions Render<TException>(Func<TException, Request, Response?> callback) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(callback);
        RenderCallbacks.Add((e, request) => e is TException typed ? callback(typed, request) : null);
        return this;
    }

    /// <summary>Laravel's <c>respond(fn ($response, $e, $request) =&gt; ...)</c>: changes every response the handler renders.</summary>
    public Exceptions Respond(Func<Response, Exception, Request, Response> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        RespondCallbacks.Add(callback);
        return this;
    }

    /// <summary>Laravel's <c>dontReport(X::class)</c>.</summary>
    public Exceptions DontReport<TException>()
    {
        DontReportTypes.Add((typeof(TException), static e => e is TException));
        return this;
    }

    /// <summary>Laravel's <c>dontReportWhen(fn ($e) =&gt; ...)</c>.</summary>
    public Exceptions DontReportWhen(Func<Exception, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        DontReportCallbacks.Add(callback);
        return this;
    }

    /// <summary>Laravel's <c>stopIgnoring(X::class)</c>: reports a type the framework or <see cref="DontReport{TException}"/> leaves out.</summary>
    public Exceptions StopIgnoring<TException>()
    {
        DontReportTypes.RemoveAll(static entry => entry.Type == typeof(TException));
        return this;
    }

    /// <summary>Laravel's <c>dontReportDuplicates()</c>: the same exception instance is reported once.</summary>
    public Exceptions DontReportDuplicates()
    {
        WithoutDuplicates = true;
        return this;
    }

    /// <summary>
    /// Laravel's <c>throttle(fn (X $e) =&gt; Limit::perMinute(1))</c>: the first callback for the type with an answer
    /// decides. Null falls through; no answer reports every exception.
    /// </summary>
    public Exceptions Throttle<TException>(Func<TException, ExceptionThrottle?> callback) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(callback);
        ThrottleCallbacks.Add(e => e is TException typed ? callback(typed) : null);
        return this;
    }

    /// <summary>Laravel's <c>context(fn ($e, $context) =&gt; [...])</c>: values added to every exception's log entry.</summary>
    public Exceptions Context(Func<Exception, IReadOnlyDictionary<string, object?>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ContextCallbacks.Add(callback);
        return this;
    }

    /// <summary>Laravel's <c>level(X::class, LogLevel::CRITICAL)</c>: the log level of a type (the first match wins).</summary>
    public Exceptions Level<TException>(LogLevel level)
    {
        Levels.Add((static e => e is TException, level));
        return this;
    }

    /// <summary>Laravel's <c>map(X::class, fn (X $e) =&gt; new Y)</c>: reports and renders the replacement instead.</summary>
    public Exceptions Map<TException>(Func<TException, Exception> map) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(map);
        Maps.Add(e => e is TException typed ? map(typed) : null);
        return this;
    }

    /// <summary>Laravel's <c>shouldRenderJsonWhen(fn ($request, $e) =&gt; ...)</c>: JSON or HTML on a web route.</summary>
    public Exceptions ShouldRenderJsonWhen(Func<Request, Exception, bool> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        RenderJsonWhen = callback;
        return this;
    }
}

/// <summary>
/// Laravel's exception <c>Handler</c>: reports (logs) and renders the exceptions requests throw. The kernel hands every
/// exception of a non-web route to it, and the web group's <c>RenderWebErrors</c> every exception of a web route.
/// Configure it with <c>WithExceptions(e =&gt; ...)</c> or <c>services.AddExceptionHandling(e =&gt; ...)</c>.
/// </summary>
public sealed class ExceptionHandler
{
    private static readonly Response FallbackServerError = Response.Json(new JsonObject { ["message"] = "Server Error" },
        JsonEncodingOptions.PrettyPrint | JsonEncodingOptions.UnescapedSlashes, 500).Freeze();

    private static ExceptionHandler? s_current;

    private readonly Exceptions _options;
    private readonly ConditionalWeakTable<Exception, object> _reported = [];
    private readonly ConcurrentDictionary<string, ThrottleWindow> _throttles = new(StringComparer.Ordinal);

    private sealed class ThrottleWindow
    {
        public long ResetsAt;
        public int Count;
    }

    internal ExceptionHandler(Exceptions options, IServiceProvider? root = null)
    {
        _options = options;
        Root = root;
    }

    /// <summary>The handler without configuration, for an application that registered none.</summary>
    internal static ExceptionHandler Default { get; } = new(new Exceptions());

    // The handler of the application whose code is running: set by the kernel for each request (only when it differs,
    // so a process with one application allocates nothing per request) and when an application starts running.
    private static readonly AsyncLocal<ExceptionHandler?> s_ambient = new();

    /// <summary>
    /// The handler the static helpers (<see cref="ErrorHelpers.Report(Exception)"/>, <c>Rescue</c>) use: the handler of
    /// the application handling the current request or running the current code; outside any (a background thread an
    /// application did not start) the handler of the application built last.
    /// </summary>
    internal static ExceptionHandler Current
    {
        get => s_ambient.Value ?? Volatile.Read(ref s_current) ?? Default;
        set => Volatile.Write(ref s_current, value);
    }

    /// <summary>Makes <paramref name="handler"/> the current one for this async flow (a request, or a running application).</summary>
    internal static void Enter(ExceptionHandler handler)
    {
        if (!ReferenceEquals(s_ambient.Value, handler))
            s_ambient.Value = handler;
    }

    // The application's root services: configuration and logging for a report outside a request.
    internal IServiceProvider? Root { get; set; }

    /// <summary>The application's handler: the registered one, or the default.</summary>
    public static ExceptionHandler For(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<ExceptionHandler>() ?? Default;
    }

    /// <summary>
    /// True when exceptions render with their details (Laravel's <c>app.debug</c>): <c>app.debug</c> is on <b>and</b>
    /// the environment is local, development, dev, testing or test. Never in production, whatever <c>APP_DEBUG</c> says.
    /// </summary>
    public static bool IsDebug(IServiceProvider? services)
    {
        if (services?.GetService<ConfigRepository>() is not { } config || config.Get("app.debug") is not true)
            return false;
        var environment = services.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
        return AppKeyStartup.IsDevelopment(environment);
    }

    // ---------------------------------------------------------------- reporting

    /// <summary>Laravel's <c>report($e)</c>: logs the exception unless it should not be reported.</summary>
    public void Report(Exception exception) => Report(exception, Root);

    /// <summary><see cref="Report(Exception)"/> with the services of a request (its logger and configuration).</summary>
    public void Report(Exception exception, IServiceProvider? services)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var mapped = Map(exception);
        if (ShouldReport(mapped))
            ReportCore(mapped, Logger(services, "LaraNet.Exceptions"), "{Message}", mapped.Message, services, request: null);
    }

    /// <summary>Laravel's <c>shouldReport($e)</c>.</summary>
    public bool ShouldReport(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_options.WithoutDuplicates && _reported.TryGetValue(exception, out _))
            return false;
        if (exception is IShouldntReport)
            return false;
        foreach (var (_, test) in _options.DontReportTypes)
        {
            if (test(exception))
                return false;
        }
        foreach (var callback in _options.DontReportCallbacks)
        {
            if (callback(exception))
                return false;
        }
        try
        {
            return !Throttled(exception);
        }
        catch (Exception)
        {
            // Laravel: rescue(..., rescue: false): a failing throttle callback does not stop the report.
            return true;
        }
    }

    private bool Throttled(Exception exception)
    {
        ExceptionThrottle? throttle = null;
        foreach (var callback in _options.ThrottleCallbacks)
        {
            if (callback(exception) is { } answer)
            {
                throttle = answer;
                break;
            }
        }
        if (throttle is null || throttle.IsUnlimited)
            return false;
        if (throttle.IsLottery)
            return Random.Shared.Next(1, throttle.OutOf + 1) > throttle.Chances;

        var key = throttle.Key ?? "illuminate:foundation:exceptions:" + exception.GetType().FullName;
        var now = Environment.TickCount64;
        var window = _throttles.GetOrAdd(key, static _ => new ThrottleWindow());
        lock (window)
        {
            if (now >= window.ResetsAt)
            {
                window.ResetsAt = now + throttle.DecaySeconds * 1000L;
                window.Count = 0;
            }
            if (window.Count >= throttle.MaxAttempts)
                return true;
            window.Count++;
            return false;
        }
    }

    private void ReportCore(Exception exception, ILogger? logger, string template, string argument, IServiceProvider? services, Request? request)
    {
        _reported.AddOrUpdate(exception, true);
        if (exception is IReportableException own && own.Report())
            return;
        foreach (var callback in _options.ReportCallbacks)
        {
            if (callback.Handles(exception) && !callback.Invoke(exception))
                return;
        }

        var level = LogLevel.Error;
        foreach (var (test, mapped) in _options.Levels)
        {
            if (test(exception))
            {
                level = mapped;
                break;
            }
        }
        var context = Context(exception);
        var events = (services ?? Root)?.GetService<IEventDispatcher>();
        if (events is not null && events.HasListeners<ExceptionReported>())
        {
            try
            {
                events.Dispatch(new ExceptionReported(exception, level, context, request));
            }
            catch
            {
                // Observability must never break exception reporting.
            }
        }
        if (logger is null)
        {
            Console.Error.WriteLine($"{template.Replace("{Message}", argument, StringComparison.Ordinal).Replace("{CorrelationId}", argument, StringComparison.Ordinal)} {exception}");
            return;
        }
        using (context is null ? null : logger.BeginScope(context))
            logger.Log(level, exception, template, argument);
    }

    private Dictionary<string, object?>? Context(Exception exception)
    {
        Dictionary<string, object?>? context = null;
        if (exception is IExceptionContext own)
        {
            foreach (var (key, value) in own.Context())
                (context ??= new(StringComparer.Ordinal))[key] = value;
        }
        foreach (var callback in _options.ContextCallbacks)
        {
            foreach (var (key, value) in callback(exception))
                (context ??= new(StringComparer.Ordinal))[key] = value;
        }
        return context;
    }

    private Exception Map(Exception exception)
    {
        foreach (var map in _options.Maps)
        {
            if (map(exception) is { } mapped)
                return mapped;
        }
        return exception;
    }

    private static ILogger? Logger(IServiceProvider? services, string category)
        => services?.GetService<ILoggerFactory>()?.CreateLogger(category);

    // ---------------------------------------------------------------- rendering

    /// <summary>
    /// Laravel's <c>render($request, $e)</c> without reporting: the response for <paramref name="exception"/>, JSON unless
    /// <paramref name="html"/> (a web route whose request does not expect JSON).
    /// </summary>
    public ValueTask<Response> RenderAsync(Request request, Exception exception, bool html = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(exception);
        return RenderCoreAsync(request, Map(exception), html);
    }

    /// <summary>
    /// The kernel's and the web group's entry: reports <paramref name="exception"/> (logged with the request's
    /// correlation ID) when it should be, then renders it. Never throws: a failure while rendering is reported and
    /// answered with a plain 500.
    /// </summary>
    internal async ValueTask<Response> HandleAsync(Request request, Exception exception, bool web, ILogger? logger, string logMessage)
    {
        string? correlationId = null;
        Exception mapped;
        try
        {
            mapped = Map(exception);
            if (ShouldReport(mapped))
            {
                correlationId = CorrelationId(request);
                ReportCore(mapped, logger ?? Logger(request.Services, "LaraNet.Exceptions"), logMessage, correlationId, request.Services, request);
            }
        }
        catch (Exception failure)
        {
            correlationId ??= CorrelationId(request);
            WriteFailure(logger, failure, correlationId);
            return FallbackServerError.WithHeader("X-Correlation-Id", correlationId);
        }

        Response response;
        try
        {
            var html = web && !(_options.RenderJsonWhen?.Invoke(request, mapped) ?? WebRequests.ExpectsJson(request));
            response = await RenderCoreAsync(request, mapped, html).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            correlationId ??= CorrelationId(request);
            WriteFailure(logger, failure, correlationId);
            return FallbackServerError.WithHeader("X-Correlation-Id", correlationId);
        }
        return correlationId is null ? response : response.WithHeader("X-Correlation-Id", correlationId);
    }

    private static void WriteFailure(ILogger? logger, Exception failure, string correlationId)
    {
        if (logger is not null)
            logger.LogError(failure, "The exception handler failed {CorrelationId}", correlationId);
        else
            Console.Error.WriteLine($"The exception handler failed {correlationId} {failure}");
    }

    private static string CorrelationId(Request request)
    {
        var correlationId = request.Header("X-Correlation-Id");
        if (string.IsNullOrEmpty(correlationId) || correlationId.Length > 128 ||
            correlationId.AsSpan().ContainsAnyExceptInRange('!', '~'))
            correlationId = request.Raw?.HttpContext.TraceIdentifier ?? Guid.NewGuid().ToString("N");
        return correlationId;
    }

    private async ValueTask<Response> RenderCoreAsync(Request request, Exception exception, bool html)
    {
        if (exception is IRenderableException own && own.Render(request) is { } rendered)
            return Finalize(rendered, exception, request);

        exception = Prepare(exception);

        foreach (var callback in _options.RenderCallbacks)
        {
            if (callback(exception, request) is { } response)
                return Finalize(response, exception, request);
        }

        return Finalize(exception switch
        {
            HttpResponseException respond => respond.Response,
            ValidationException invalid => Response.ValidationFailed(invalid.Errors, 422),
            _ => html ? await HtmlAsync(request, exception).ConfigureAwait(false) : Json(request, exception),
        }, exception, request);
    }

    private Response Finalize(Response response, Exception exception, Request request)
    {
        foreach (var callback in _options.RespondCallbacks)
            response = callback(response, exception, request);
        return response;
    }

    // Laravel's prepareException, for the exceptions LaraNet has.
    internal static Exception Prepare(Exception exception) => exception switch
    {
        ModelNotFoundException => new NotFoundHttpException(exception.Message, exception),
        AuthorizationException { HasStatus: true } denied => new HttpException(denied.Status!.Value,
            !denied.HasResponse || string.IsNullOrEmpty(denied.Response.Message)
                ? HttpStatusText.TryGet(denied.Status.Value) ?? "Whoops, looks like something went wrong."
                : denied.Response.Message,
            exception),
        AuthorizationException denied => new AccessDeniedHttpException(denied.Message, exception),
        _ => exception,
    };

    // The status of an HTTP exception (400-599), or null for one that renders as a 500.
    internal static int? HttpStatus(Exception exception)
        => exception is IHttpStatusException { StatusCode: >= 400 and <= 599 } http ? http.StatusCode : null;

    private static Response Json(Request request, Exception exception)
    {
        var status = HttpStatus(exception);
        JsonObject body = IsDebug(request.Services)
            ? DebugPage.Json(exception, request.Services)
            : new JsonObject { ["message"] = status is null ? "Server Error" : exception.Message };
        var response = Response.Json(body, JsonEncodingOptions.PrettyPrint | JsonEncodingOptions.UnescapedSlashes, status ?? 500);
        return WithHeaders(response, exception);
    }

    private static async ValueTask<Response> HtmlAsync(Request request, Exception exception)
    {
        var status = HttpStatus(exception);
        if (status is null && IsDebug(request.Services))
            return Response.Html(DebugPage.Html(exception, request), 500);
        var code = status ?? 500;
        // Laravel's default 403 view shows the exception's message; the others show the status text only.
        var message = code == 403 && !string.IsNullOrEmpty(exception.Message) ? exception.Message : null;
        var pages = request.Services.GetService<IHtmlErrorPages>() ?? new DefaultHtmlErrorPages();
        var page = await pages.RenderPageAsync(code, request, message).ConfigureAwait(false);
        return status is null ? page : WithHeaders(page, exception);
    }

    private static Response WithHeaders(Response response, Exception exception)
    {
        if (exception is HttpException { Headers.Count: > 0 } http)
        {
            foreach (var (name, value) in http.Headers)
                response = response.WithHeader(name, value);
        }
        return response;
    }
}

/// <summary>Startup checks for the exception handler.</summary>
internal static class ExceptionHandlerStartup
{
    /// <summary>
    /// Makes the application's handler the one the static report helpers use, and warns when <c>APP_DEBUG</c> is on in
    /// an environment where LaraNet ignores it (anything but local, development, dev, testing and test).
    /// </summary>
    public static void Validate(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var handler = ExceptionHandler.For(services);
        if (!ReferenceEquals(handler, ExceptionHandler.Default))
            handler.Root = services;
        ExceptionHandler.Current = handler;

        if (services.GetService<ConfigRepository>()?.Get("app.debug") is not true)
            return;
        var environment = services.GetService<ApplicationEnvironment>()?.Name ?? AppKeyStartup.EnvironmentName();
        if (AppKeyStartup.IsDevelopment(environment))
            return;
        const string warning = "WARNING: APP_DEBUG is on in the {Environment} environment. LaraNet ignores it there: error pages and JSON " +
                               "errors never show exception details outside local, development, dev, testing and test. Turn APP_DEBUG off.";
        if (services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Exceptions") is { } logger)
            logger.LogWarning(warning, environment);
        else
            Console.Error.WriteLine(warning.Replace("{Environment}", environment, StringComparison.Ordinal));
    }
}

/// <summary>Registers the exception handler.</summary>
public static class ExceptionHandlingServiceCollectionExtensions
{
    /// <summary>
    /// Laravel's <c>withExceptions</c>: configures the application's <see cref="ExceptionHandler"/>. Called again, it
    /// adds to the same configuration.
    /// </summary>
    public static IServiceCollection AddExceptionHandling(this IServiceCollection services, Action<Exceptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.LastOrDefault(static d => d.ServiceType == typeof(Exceptions))?.ImplementationInstance as Exceptions;
        if (options is null)
        {
            options = new Exceptions();
            services.AddSingleton(options);
            services.AddSingleton(new ExceptionHandler(options));
        }
        configure?.Invoke(options);
        return services;
    }
}

/// <summary><c>request.Report(e)</c>.</summary>
public static class ExceptionRequestExtensions
{
    /// <summary>Laravel's <c>report($e)</c> inside a request: the request's application handler and logger.</summary>
    public static void Report(this Request request, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(request);
        ExceptionHandler.For(request.Services).Report(exception, request.Services);
    }

    /// <summary>Laravel's <c>rescue()</c> inside a request: the callback's value, or <paramref name="rescue"/> after reporting.</summary>
    public static T? Rescue<T>(this Request request, Func<T> callback, T? rescue = default, bool report = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(callback);
        try
        {
            return callback();
        }
        catch (Exception error)
        {
            if (report)
                request.Report(error);
            return rescue;
        }
    }
}
