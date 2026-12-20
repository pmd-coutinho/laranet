using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Http;

/// <summary>A typed JSON body validated before invoking its controller.</summary>
public interface IFormRequest
{
    /// <summary>
    /// Return field errors, or null on success. With <see cref="Rules()"/> this is the escape hatch: it runs after the
    /// rules and its messages are added to theirs.
    /// </summary>
    Dictionary<string, string[]>? Validate() => null;

    /// <summary>
    /// M15: Laravel's <c>rules()</c>, checked against the bound form (its members by JSON name). Null (the default)
    /// keeps validation to <see cref="Validate()"/>. The generator checks the rule strings and the form's members (LN200-LN210; LN211-LN219 are reserved).
    /// </summary>
    global::LaraNet.Core.Validation.RuleSet? Rules() => null;

    /// <summary>
    /// Request-aware overload of <see cref="Rules()"/> (for rules that depend on the current user or request, such as
    /// <c>Rule.Unique&lt;User&gt;("email").Ignore(request.GetUser&lt;User&gt;()!.Id)</c>). Defaults to <see cref="Rules()"/>.
    /// </summary>
    global::LaraNet.Core.Validation.RuleSet? Rules(Request request) => Rules();

    /// <summary>Messages by <c>attribute.rule</c> or <c>rule</c> (Laravel's <c>messages()</c>).</summary>
    IReadOnlyDictionary<string, string>? Messages() => null;

    /// <summary>Display names by attribute (Laravel's <c>attributes()</c>).</summary>
    IReadOnlyDictionary<string, string>? Attributes() => null;

    /// <summary>Stops at the first attribute that fails (Laravel's <c>$stopOnFirstFailure</c>).</summary>
    bool StopOnFirstFailure => false;

    /// <summary>
    /// Laravel's <c>prepareForValidation()</c>: changes the data the rules see (the bound form is not changed).
    /// </summary>
    void PrepareForValidation(global::LaraNet.Core.Validation.ValidationArray data)
    {
    }

    /// <summary>
    /// Laravel's <c>withValidator()</c> and <c>after()</c>: configure the validator before it runs, for instance
    /// <c>validator.After(v =&gt; ...)</c> or <c>validator.Sometimes(...)</c>.
    /// </summary>
    void WithValidator(global::LaraNet.Core.Validation.Validator validator)
    {
    }

    /// <summary>
    /// M24: Laravel's <c>authorize()</c>, checked before the rules: return <c>request.Gate().Allows("ability")</c>, a
    /// bool or a <see cref="global::LaraNet.Core.Auth.PolicyResult"/>. A denial throws
    /// <see cref="global::LaraNet.Core.Auth.AuthorizationException"/>, which the exception handler renders as 403 (or
    /// the denial's status). Allowed by default, as when Laravel's form request has no <c>authorize()</c>.
    /// </summary>
    global::LaraNet.Core.Auth.PolicyResult Authorize(Request request) => global::LaraNet.Core.Auth.PolicyResult.Allow();
}

/// <summary>Common response contract for generated JSON body binding.</summary>
public static class FormRequest
{
    public static Response InvalidJson { get; } = Response.Json(
        new RequestError("Invalid JSON request payload."), RequestJsonContext.Default.RequestError, 400).Freeze();

    private static readonly Response UnsupportedMediaType = Response.Json(
        new RequestError("Expected a JSON content type."), RequestJsonContext.Default.RequestError, 415).Freeze();

    public static Response? CheckContentType(Request request)
    {
        if (request.Raw is not { } raw)
            return null;

        var contentType = raw.ContentType;
        if (string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(contentType, "application/json; charset=utf-8", StringComparison.OrdinalIgnoreCase) ||
            raw.HasJsonContentType())
            return null;

        return raw.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false
            ? InvalidJson
            : UnsupportedMediaType;
    }

    /// <summary>Bind a generated form. Incomplete JSON and JSON null both map to a 400.</summary>
    public static ValueTask<T?> ReadJsonAsync<T>(Request request, JsonTypeInfo<T> typeInfo)
        where T : class, IFormRequest
    {
        // M25: TrimStrings and ConvertEmptyStringsToNull rewrite the body's strings first.
        if (Middleware.RequestInput.Active(request))
            return Middleware.RequestInput.ReadJsonAsync(request, typeInfo, static (body, info) => DeserializeForm(body.Span, info));

                // Bound the extra syntax pass. Only inspect a complete body already buffered by Kestrel.
        const int maxProbeBytes = 4096;
        if (request.Raw is not { ContentLength: > 0 and <= maxProbeBytes } raw ||
            typeInfo.Kind != JsonTypeInfoKind.Object)
            return request.JsonAsync(typeInfo, request.Aborted);

        request.Aborted.ThrowIfCancellationRequested();
        var pipe = raw.BodyReader;
        if (pipe.TryRead(out var result))
        {
            var buffer = result.Buffer;
            if (result.IsCanceled || request.Aborted.IsCancellationRequested)
            {
                pipe.AdvanceTo(buffer.Start, buffer.End);
                throw new OperationCanceledException(request.Aborted);
            }

            if (result.IsCompleted && buffer.IsSingleSegment && buffer.Length <= maxProbeBytes)
            {
                try
                {
                    return ValueTask.FromResult(DeserializeForm(buffer.FirstSpan, typeInfo));
                }
                finally
                {
                    pipe.AdvanceTo(buffer.End);
                }
            }

            // Retain every byte without rewinding an earlier middleware's examined position.
            pipe.AdvanceTo(buffer.Start, buffer.End);
        }

        // Keep converters on the same contiguous token representation for fragmented requests.
        return JsonSerializer.DeserializeAsync(pipe.AsStream(leaveOpen: true), typeInfo, request.Aborted);
    }

    private static T? DeserializeForm<T>(ReadOnlySpan<byte> body, JsonTypeInfo<T> typeInfo) where T : class
    {
        // The stream overload consumes a leading UTF-8 BOM. The span overload does not.
        if (body.StartsWith("\uFEFF"u8))
            body = body[3..];

        var options = typeInfo.Options;
        var state = new JsonReaderState(new JsonReaderOptions
        {
            AllowTrailingCommas = options.AllowTrailingCommas,
            CommentHandling = options.ReadCommentHandling,
            MaxDepth = options.MaxDepth
        });
        // A non-final reader signals incomplete input without throwing. We know the
        // full body is here, so there is no more input to wait for. Deserialize the
        // original span to preserve converter behavior and check all trailing bytes.
        var reader = new Utf8JsonReader(body, isFinalBlock: false, state);
        return reader.Read() && reader.TrySkip() ? JsonSerializer.Deserialize(body, typeInfo) : null;
    }

    public static Response BodyReadFailure(int statusCode) => Response.Json(
        new RequestError("Unable to read request body."), RequestJsonContext.Default.RequestError, statusCode);

    /// <summary>
    /// Used by generated dispatchers of a form with required members. Returns the 400 for a <c>null</c> payload;
    /// otherwise returns null and gives the errors <see cref="IFormRequest.Validate"/> returned, or null when it
    /// returned none, so the dispatcher can add the required-member errors to the same 422.
    /// </summary>
    [Obsolete("Validates without authorizing: the form's Authorize(Request) is not checked, because there is no request. Use LocalizedValidation.Validate(payload, request), which authorizes after PrepareForValidation as Laravel does, or check form.Authorize(request) yourself.")]
    public static Response? Validate<T>(T payload, out Dictionary<string, string[]>? errors)
    {
        errors = null;
        if (payload is null)
            return InvalidJson;
        if (payload is IFormRequest form && Validation.FormValidation.Run(form, Localization.ValidationMessages.Default) is { Count: > 0 } validateErrors)
            errors = validateErrors;
        return null;
    }

    [Obsolete("Validates without authorizing: the form's Authorize(Request) is not checked, because there is no request. Use LocalizedValidation.Validate(payload, request), which authorizes after PrepareForValidation as Laravel does, or check form.Authorize(request) yourself.")]
    public static Response? Validate<T>(T payload)
    {
        if (payload is null)
            return InvalidJson;

        if (payload is IFormRequest form && Validation.FormValidation.Run(form, Localization.ValidationMessages.Default) is { Count: > 0 } errors)
            return Response.Json(new FormErrors(errors), RequestJsonContext.Default.FormErrors, 422);

        return null;
    }
}

internal sealed record RequestError(string Error);
internal sealed record FormErrors(Dictionary<string, string[]> Errors);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RequestError))]
[JsonSerializable(typeof(FormErrors))]
internal sealed partial class RequestJsonContext : JsonSerializerContext;
