using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace LaraNet.Core.Http;

/// <summary>A typed JSON body validated before invoking its controller.</summary>
public interface IFormRequest
{
    /// <summary>Return field errors, or null on success.</summary>
    Dictionary<string, string[]>? Validate();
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
        if (request.Raw is not { } raw || raw.HasJsonContentType())
            return null;

        return raw.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false
            ? InvalidJson
            : UnsupportedMediaType;
    }

    public static Response BodyReadFailure(int statusCode) => Response.Json(
        new RequestError("Unable to read request body."), RequestJsonContext.Default.RequestError, statusCode);

    public static Response? Validate<T>(T payload)
    {
        if (payload is null)
            return InvalidJson;

        if (payload is IFormRequest form && form.Validate() is { Count: > 0 } errors)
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
