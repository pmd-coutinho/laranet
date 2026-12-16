// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Testing\TestResponse (its session failure messages).
// See THIRD-PARTY-NOTICES.md.
using System.Text.Json.Nodes;
using LaraNet.Core.Web;

namespace LaraNet.Testing;

public sealed partial class TestResponse
{
    private Dictionary<string, string[]>? _sessionErrors;

    /// <summary>The validation errors flashed to the session, by field; null without a session.</summary>
    public IReadOnlyDictionary<string, string[]>? SessionErrors()
    {
        if (Session is null)
            return null;
        if (_sessionErrors is not null)
            return _sessionErrors;
        _sessionErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (Session.Data.TryGetValue(Core.Web.Session.ErrorsKey, out var json) && JsonNode.Parse(json) is JsonObject obj)
        {
            foreach (var (field, messages) in obj)
                _sessionErrors[field] = messages is JsonArray list ? list.Select(static m => m?.ToString() ?? string.Empty).ToArray() : [];
        }
        return _sessionErrors;
    }

    private SessionState RequireSession()
        => Session ?? throw new AssertionFailedException("The test has no session: no web route has started one, and the response saved none.");

    /// <summary>A value of the saved session, or null.</summary>
    public string? SessionValue(string key) => Session is { } s && s.Data.TryGetValue(key, out var value) ? value : null;

    /// <summary>Asserts that the session has <paramref name="key"/>, equal to <paramref name="value"/> when given (Laravel's <c>assertSessionHas</c>).</summary>
    public TestResponse AssertSessionHas(string key, string? value = null)
    {
        var session = RequireSession();
        Check.That(session.Data.TryGetValue(key, out var actual), $"Session is missing expected key [{key}].");
        if (value is not null)
            Check.That(actual == value, $"The value of [{key}] in the session does not match the expected value.\nExpected: {value}\nActual: {actual}");
        return this;
    }

    /// <summary>Asserts that the session value at <paramref name="key"/> passes <paramref name="predicate"/>.</summary>
    public TestResponse AssertSessionHas(string key, Func<string, bool> predicate)
    {
        AssertSessionHas(key);
        Check.That(predicate(Session!.Data[key]), $"Failed asserting that the session value at [{key}] passes the callback: it is [{Session.Data[key]}].");
        return this;
    }

    /// <summary>Asserts every key, with its value (Laravel's <c>assertSessionHasAll</c>).</summary>
    public TestResponse AssertSessionHasAll(IEnumerable<KeyValuePair<string, string>> values)
    {
        foreach (var (key, value) in values)
            AssertSessionHas(key, value);
        return this;
    }

    /// <summary>
    /// Asserts that the session does not have <paramref name="key"/> (Laravel's <c>assertSessionMissing</c>). With no
    /// session at all it passes, as an empty Laravel session store does.
    /// </summary>
    public TestResponse AssertSessionMissing(string key)
    {
        if (Session is { } session)
            Check.That(!session.Data.ContainsKey(key), $"Session has unexpected key [{key}].");
        return this;
    }

    /// <summary>Asserts flashed validation errors for every field (Laravel's <c>assertSessionHasErrors</c>).</summary>
    public TestResponse AssertSessionHasErrors(params string[] fields)
    {
        RequireSession();
        var errors = SessionErrors()!;
        if (fields.Length == 0)
            Check.That(errors.Count > 0, "Session has no errors.");
        foreach (var field in fields)
            Check.That(errors.ContainsKey(field), $"Session missing error: {field}\n\nThe session has these errors: {string.Join(", ", errors.Keys)}");
        return this;
    }

    /// <summary>Asserts flashed validation errors with these exact messages (Laravel's <c>assertSessionHasErrors(['field' =&gt; 'message'])</c>).</summary>
    public TestResponse AssertSessionHasErrors(IEnumerable<KeyValuePair<string, string>> messages)
    {
        RequireSession();
        var errors = SessionErrors()!;
        foreach (var (field, message) in messages)
        {
            Check.That(errors.TryGetValue(field, out var actual), $"Session missing error: {field}");
            Check.That(actual!.Contains(message), $"Failed asserting that the session errors for [{field}] contain [{message}]: they are [{string.Join(" | ", actual!)}].");
        }
        return this;
    }

    /// <summary>Asserts no flashed validation errors (Laravel's <c>assertSessionHasNoErrors</c>).</summary>
    public TestResponse AssertSessionHasNoErrors()
    {
        var errors = SessionErrors() ?? new Dictionary<string, string[]>();
        Check.That(errors.Count == 0, $"Session has unexpected errors:\n\n{string.Join("\n", errors.Select(static e => $"{e.Key}: {string.Join(" | ", e.Value)}"))}");
        return this;
    }

    /// <summary>Asserts no flashed errors for the fields, or none at all (Laravel's <c>assertSessionDoesntHaveErrors</c>).</summary>
    public TestResponse AssertSessionDoesntHaveErrors(params string[] fields)
    {
        if (fields.Length == 0)
            return AssertSessionHasNoErrors();
        var errors = SessionErrors() ?? new Dictionary<string, string[]>();
        foreach (var field in fields)
            Check.That(!errors.ContainsKey(field), $"Session has unexpected error: {field}");
        return this;
    }

    /// <summary>Asserts old input flashed for <paramref name="field"/>, equal to <paramref name="value"/> when given (Laravel's <c>assertSessionHasInput</c>).</summary>
    public TestResponse AssertSessionHasInput(string field, string? value = null)
    {
        var session = RequireSession();
        var input = session.Data.TryGetValue(Core.Web.Session.OldInputKey, out var json) && JsonNode.Parse(json) is JsonObject obj ? obj : [];
        Check.That(input.ContainsKey(field), $"Session is missing expected old input [{field}].");
        if (value is not null)
            Check.That(input[field]?.ToString() == value, $"The old input [{field}] is [{input[field]}], not [{value}].");
        return this;
    }
}
