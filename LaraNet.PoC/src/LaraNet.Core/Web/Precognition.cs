using System.Text.RegularExpressions;
using LaraNet.Core.Http;

namespace LaraNet.Core.Web;

/// <summary>
/// Laravel Precognition (M11): a request with <c>Precognition: true</c> runs the route's middleware, binding and
/// <c>IFormRequest.Validate()</c>, and never the action. Valid input answers 204 with <c>Precognition-Success: true</c>;
/// invalid input answers 422 with the errors, limited to the fields in <c>Precognition-Validate-Only</c> when the
/// client sends it (an answer with no errors left is a 204). Add <see cref="HandlePrecognitiveRequests"/> to the routes.
/// </summary>
public static class Precognition
{
    private const string ItemKey = "LaraNet.Precognitive";
    private static readonly object Flag = new();

    /// <summary>True when <see cref="HandlePrecognitiveRequests"/> accepted this request as precognitive (Laravel's <c>isPrecognitive()</c>).</summary>
    public static bool IsPrecognitive(Request request) => request.GetItem<object>(ItemKey) is not null;

    /// <summary>The answer to a precognitive request that passed validation: 204 with <c>Precognition-Success: true</c>.</summary>
    public static Response Success() => Response.Empty(204).WithHeader("Precognition-Success", "true");

    /// <summary>
    /// Called by generated web-form dispatchers after binding and validation, and by web routes without a form body
    /// before their action: the success answer when the request is precognitive, else null.
    /// </summary>
    public static Response? Intercept(Request request) => IsPrecognitive(request) ? Success() : null;

    internal static void Mark(Request request) => request.SetItem(ItemKey, Flag);

    /// <summary>
    /// Laravel's 422 for a precognitive request: <c>{"message": ..., "errors": {...}}</c>, the message being the first
    /// error and "(and N more errors)", as <c>ValidationException::summarize</c> writes it.
    /// </summary>
    internal static Response ValidationFailed(Dictionary<string, string[]> errors)
    {
        var messages = errors.Values.SelectMany(static m => m).ToList();
        var message = messages.Count == 0 ? "The given data was invalid." : messages[0];
        if (messages.Count > 1)
            message += $" (and {messages.Count - 1} more {(messages.Count == 2 ? "error" : "errors")})";
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("message", message);
            writer.WriteStartObject("errors");
            foreach (var (field, fieldMessages) in errors)
            {
                writer.WriteStartArray(field);
                foreach (var fieldMessage in fieldMessages)
                    writer.WriteStringValue(fieldMessage);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Response.Utf8(buffer.WrittenMemory, "application/json", 422);
    }

    /// <summary>
    /// Keeps the errors of the fields named in <c>Precognition-Validate-Only</c> (comma separated, <c>*</c> matching
    /// one segment), as Laravel filters the rules it validates.
    /// </summary>
    internal static Dictionary<string, string[]> Filter(Dictionary<string, string[]> errors, string validateOnly)
    {
        var patterns = validateOnly.Split(',')
            .Select(static p => new Regex("^" + Regex.Escape(p).Replace("\\*", "[^.]+", StringComparison.Ordinal) + "$", RegexOptions.CultureInvariant))
            .ToArray();
        var kept = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (field, messages) in errors)
        {
            if (patterns.Any(p => p.IsMatch(field)))
                kept[field] = messages;
        }
        return kept;
    }
}

/// <summary>
/// Laravel's <c>HandlePrecognitiveRequests</c> middleware. A request with <c>Precognition: true</c> is marked
/// precognitive; the route answers 204 instead of running its action, or 422 with the validation errors (JSON, never
/// a redirect). Every response gets <c>Vary: Precognition</c>, and a precognitive one <c>Precognition: true</c>.
/// </summary>
public sealed class HandlePrecognitiveRequests : IMiddleware
{
    public async ValueTask<Response> HandleAsync(Request request, NextMiddleware next)
    {
        if (request.Header("Precognition") != "true")
            return Inertia.HandleInertiaRequests.AppendVary(await next(request).ConfigureAwait(false), "Precognition");

        Precognition.Mark(request);
        var response = await next(request).ConfigureAwait(false);
        if (response.StatusCode == 422 && WebRequests.ValidationErrors(response) is { } errors)
        {
            var kept = request.Header("Precognition-Validate-Only") is { } only ? Precognition.Filter(errors, only) : errors;
            response = kept.Count == 0 ? Precognition.Success() : Precognition.ValidationFailed(kept);
        }
        return Inertia.HandleInertiaRequests.AppendVary(response.WithHeader("Precognition", "true"), "Precognition");
    }
}
