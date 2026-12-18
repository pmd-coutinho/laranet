using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using LaraNet.Core.Http;
using LaraNet.Core.Views;
using LaraNet.Core.Web;

namespace LaraNet.Core.Exceptions;

/// <summary>
/// Symfony's <c>HttpException</c>, which Laravel's <c>abort()</c> throws: an HTTP error status with a message the client
/// sees (never put a secret in it) and response headers. The exception handler renders it and does not report it.
/// </summary>
public class HttpException : Exception, IHttpStatusException
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    /// <summary>An HTTP error with <paramref name="statusCode"/>, a message (empty by default, as in Laravel) and headers.</summary>
    public HttpException(int statusCode, string? message = null, Exception? innerException = null, IReadOnlyDictionary<string, string>? headers = null)
        : base(message ?? string.Empty, innerException)
    {
        StatusCode = statusCode;
        Headers = headers ?? NoHeaders;
    }

    /// <summary>The response status.</summary>
    public int StatusCode { get; }

    /// <summary>The response headers (Laravel's <c>getHeaders()</c>).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }
}

/// <summary>Symfony's <c>NotFoundHttpException</c>: <c>abort(404)</c>, a missing route model.</summary>
public class NotFoundHttpException(string? message = null, Exception? innerException = null, IReadOnlyDictionary<string, string>? headers = null)
    : HttpException(404, message, innerException, headers);

/// <summary>Symfony's <c>AccessDeniedHttpException</c>: a 403, as a denied gate without a status becomes.</summary>
public class AccessDeniedHttpException(string? message = null, Exception? innerException = null, IReadOnlyDictionary<string, string>? headers = null)
    : HttpException(403, message, innerException, headers);

/// <summary>Laravel's <c>HttpResponseException</c>: <c>abort($response)</c>. The handler returns the response as it is.</summary>
public sealed class HttpResponseException(Response response) : Exception("HTTP response exception.")
{
    /// <summary>The response to send.</summary>
    public Response Response { get; } = response ?? throw new ArgumentNullException(nameof(response));
}

/// <summary>
/// Laravel's <c>abort</c>, <c>abort_if</c>, <c>abort_unless</c>, <c>report</c>, <c>report_if</c>, <c>report_unless</c>
/// and <c>rescue</c> helpers: <c>using static LaraNet.Core.Exceptions.ErrorHelpers;</c>. The report helpers use the
/// handler of the application built last in the process (one per process in production); in tests with several
/// applications, prefer <c>request.Report(e)</c>, which uses the request's own application.
/// </summary>
public static class ErrorHelpers
{
    /// <summary>
    /// Laravel's <c>abort($code, $message, $headers)</c>: throws <see cref="NotFoundHttpException"/> for 404, otherwise
    /// <see cref="HttpException"/>.
    /// </summary>
    [DoesNotReturn]
    public static void Abort(int code, string message = "", IReadOnlyDictionary<string, string>? headers = null)
        => throw (code == 404 ? new NotFoundHttpException(message, null, headers) : new HttpException(code, message, null, headers));

    /// <summary>Laravel's <c>abort($response)</c>: throws <see cref="HttpResponseException"/>.</summary>
    [DoesNotReturn]
    public static void Abort(Response response) => throw new HttpResponseException(response);

    /// <summary>Laravel's <c>abort_if</c>.</summary>
    public static void AbortIf([DoesNotReturnIf(true)] bool condition, int code, string message = "", IReadOnlyDictionary<string, string>? headers = null)
    {
        if (condition)
            Abort(code, message, headers);
    }

    /// <summary>Laravel's <c>abort_if($condition, $response)</c>.</summary>
    public static void AbortIf([DoesNotReturnIf(true)] bool condition, Response response)
    {
        if (condition)
            Abort(response);
    }

    /// <summary>Laravel's <c>abort_unless</c>.</summary>
    public static void AbortUnless([DoesNotReturnIf(false)] bool condition, int code, string message = "", IReadOnlyDictionary<string, string>? headers = null)
    {
        if (!condition)
            Abort(code, message, headers);
    }

    /// <summary>Laravel's <c>abort_unless($condition, $response)</c>.</summary>
    public static void AbortUnless([DoesNotReturnIf(false)] bool condition, Response response)
    {
        if (!condition)
            Abort(response);
    }

    /// <summary>Laravel's <c>report($e)</c>: reports without rendering, through the application's handler.</summary>
    public static void Report(Exception exception) => ExceptionHandler.Current.Report(exception);

    /// <summary>Laravel's <c>report('message')</c>: reports a plain <see cref="Exception"/> with the message.</summary>
    public static void Report(string message) => Report(new Exception(message));

    /// <summary>Laravel's <c>report_if</c>.</summary>
    public static void ReportIf(bool condition, Exception exception)
    {
        if (condition)
            Report(exception);
    }

    /// <summary>Laravel's <c>report_if($condition, 'message')</c>.</summary>
    public static void ReportIf(bool condition, string message)
    {
        if (condition)
            Report(message);
    }

    /// <summary>Laravel's <c>report_unless</c>.</summary>
    public static void ReportUnless(bool condition, Exception exception)
    {
        if (!condition)
            Report(exception);
    }

    /// <summary>Laravel's <c>report_unless($condition, 'message')</c>.</summary>
    public static void ReportUnless(bool condition, string message)
    {
        if (!condition)
            Report(message);
    }

    /// <summary>
    /// Laravel's <c>rescue($callback, $rescue, $report)</c>: the callback's value, or <paramref name="rescue"/> when it
    /// throws; the exception is reported unless <paramref name="report"/> is false.
    /// </summary>
    public static T? Rescue<T>(Func<T> callback, T? rescue = default, bool report = true)
        => Rescue(callback, _ => rescue, _ => report);

    /// <summary><c>rescue($callback, fn ($e) =&gt; ..., fn ($e) =&gt; ...)</c>: the rescue value and the report decision from callbacks.</summary>
    public static T Rescue<T>(Func<T> callback, Func<Exception, T> rescue, Func<Exception, bool>? report = null)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentNullException.ThrowIfNull(rescue);
        try
        {
            return callback();
        }
        catch (Exception error)
        {
            if (report?.Invoke(error) ?? true)
                Report(error);
            return rescue(error);
        }
    }

    /// <summary><c>rescue($callback)</c> for a callback without a value.</summary>
    public static void Rescue(Action callback, bool report = true)
    {
        ArgumentNullException.ThrowIfNull(callback);
        try
        {
            callback();
        }
        catch (Exception error)
        {
            if (report)
                Report(error);
        }
    }

    /// <summary><see cref="Rescue{T}(Func{T}, T, bool)"/> for an asynchronous callback.</summary>
    public static async Task<T?> RescueAsync<T>(Func<Task<T>> callback, T? rescue = default, bool report = true)
    {
        ArgumentNullException.ThrowIfNull(callback);
        try
        {
            return await callback().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (report)
                Report(error);
            return rescue;
        }
    }
}

/// <summary>
/// The compiled error views: <c>Views/errors/404.blade.html</c>, <c>errors/4xx</c>, <c>errors/5xx</c> with
/// <c>@model(LaraNet.Core.Web.ErrorPage)</c>, registered by the generator (Laravel's <c>errors::</c> views).
/// </summary>
public static class ErrorViews
{
    private static readonly ConcurrentDictionary<string, Func<ErrorPage, Template>> s_views = new(StringComparer.Ordinal);

    /// <summary>Called by generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Register(string viewName, Func<ErrorPage, Template> factory)
    {
        ArgumentNullException.ThrowIfNull(viewName);
        ArgumentNullException.ThrowIfNull(factory);
        s_views[viewName] = factory;
    }

    /// <summary>True when a view for <paramref name="statusCode"/> (its own, or its class's) is compiled.</summary>
    public static bool Has(int statusCode) => Find(statusCode) is not null;

    /// <summary>The view for the page's status: <c>errors.{status}</c>, then <c>errors.{N}xx</c>; null when neither exists.</summary>
    public static Template? Create(ErrorPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return Find(page.StatusCode)?.Invoke(page);
    }

    private static Func<ErrorPage, Template>? Find(int statusCode)
    {
        if (s_views.IsEmpty)
            return null;
        if (s_views.TryGetValue("errors." + statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture), out var exact))
            return exact;
        return s_views.TryGetValue("errors." + (statusCode / 100).ToString(System.Globalization.CultureInfo.InvariantCulture) + "xx", out var range)
            ? range
            : null;
    }
}

/// <summary>
/// M25: Laravel's <c>PostTooLargeException</c>, a 413: <c>ValidatePostSize</c> throws it with "The POST data is too large."
/// and <c>TrimStrings</c>/<c>ConvertEmptyStringsToNull</c> with "The cumulative size of the input keys is too large."
/// </summary>
public class PostTooLargeException(string? message = null, Exception? innerException = null, IReadOnlyDictionary<string, string>? headers = null)
    : HttpException(413, message, innerException, headers);

/// <summary>M25: Laravel's <c>MalformedUrlException</c>, a 400 "Malformed URL." from <c>ValidatePathEncoding</c>.</summary>
public class MalformedUrlException(Exception? innerException = null)
    : HttpException(400, "Malformed URL.", innerException, null);
