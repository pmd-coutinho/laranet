using System.Collections.Concurrent;
using System.Reflection;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;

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

    private const string GuardKey = "LaraNet.Precognitive.Guarded";
    private static readonly ConcurrentDictionary<MethodInfo, byte> SelfIntercepting = new();

    // The class the route generator writes its dispatchers into, in each application assembly.
    private const string GeneratedDispatchersType = "LaraNet.Generated.GeneratedDispatchers";

    /// <summary>
    /// For generated code only; do not call it. <paramref name="dispatcher"/> is a static method of the route
    /// generator's <c>LaraNet.Generated.GeneratedDispatchers</c>, which answers a precognitive request with
    /// <see cref="Intercept"/> after binding, validation and policies and never calls its action. The router runs it for
    /// a precognitive request; any other handler gets the success answer before it runs. Any other method throws
    /// <see cref="ArgumentException"/>, so a hand-written handler can never be trusted to stop a precognitive request
    /// itself (review V1-2). The method is public only because generated code lives in the application's assembly.
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public static void RegisterDispatcher(RouteHandler dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (dispatcher.Target is not null || !dispatcher.Method.IsStatic
            || dispatcher.Method.DeclaringType?.FullName != GeneratedDispatchersType)
            throw new ArgumentException(
                "Only the route generator's dispatchers (LaraNet.Generated.GeneratedDispatchers) may be registered: the router trusts them to answer a precognitive request without running the action.",
                nameof(dispatcher));
        SelfIntercepting[dispatcher.Method] = 0;
    }

    /// <summary>True when <paramref name="handler"/> is a generated dispatcher that stops a precognitive request itself.</summary>
    internal static bool InterceptsItself(RouteHandler handler)
        => handler.Target is null && !SelfIntercepting.IsEmpty && SelfIntercepting.ContainsKey(handler.Method);

    /// <summary>
    /// Marks a precognitive request that the router hands to a self-intercepting dispatcher. Only such a request may
    /// have its rules filtered by <c>Precognition-Validate-Only</c>: a filtered rule set is never followed by an action.
    /// </summary>
    internal static void Guard(Request request) => request.SetItem(GuardKey, Flag);

    /// <summary>True when the request is precognitive and the router guarantees that no action runs for it.</summary>
    internal static bool IsGuarded(Request request) => IsPrecognitive(request) && request.GetItem<object>(GuardKey) is not null;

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
        var patterns = validateOnly.Split(',');
        var kept = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (field, messages) in errors)
        {
            if (Validation.Internal.WildcardKey.MatchesAny(patterns, field))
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
    /// <summary>The shared instance (the middleware has no state), for the <c>precognitive</c> alias without <c>AddInertia</c>.</summary>
    internal static readonly HandlePrecognitiveRequests Instance = new();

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
