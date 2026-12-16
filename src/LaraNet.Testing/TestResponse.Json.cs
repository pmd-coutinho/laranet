// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Testing\TestResponse and AssertableJsonString (their failure messages).
// See THIRD-PARTY-NOTICES.md.
using System.Text.Json.Nodes;
using LaraNet.Testing.Json;

namespace LaraNet.Testing;

public sealed partial class TestResponse
{
    /// <summary>
    /// Asserts that the JSON contains <paramref name="expected"/>: every key it has, with the same value, nested objects
    /// and lists matched the same way (Laravel's <c>assertJson($array)</c>). <paramref name="strict"/> compares types as
    /// <c>assertSame</c>; by default a number also matches its string form, as PHP's <c>==</c> does.
    /// </summary>
    public TestResponse AssertJson(JsonNode expected, bool strict = false)
    {
        var actual = Json();
        Check.That(JsonCompare.Subset(expected, actual, strict),
            $"Unable to find JSON:\n\n{JsonPath.Show(expected)}\n\nwithin response JSON:\n\n{JsonPath.Show(actual)}");
        return this;
    }

    /// <summary>Asserts that the JSON contains the JSON text <paramref name="expectedJson"/>, as <see cref="AssertJson(JsonNode, bool)"/>.</summary>
    public TestResponse AssertJson(string expectedJson, bool strict = false) => AssertJson(JsonNode.Parse(expectedJson)!, strict);

    /// <summary>
    /// Runs fluent assertions on the JSON (Laravel's <c>assertJson(fn (AssertableJson $json) =&gt; ...)</c>). When the
    /// JSON is an object, every top-level key must be checked unless the callback calls <c>Etc()</c>.
    /// </summary>
    public TestResponse AssertJson(Action<AssertableJson> assert)
    {
        ArgumentNullException.ThrowIfNull(assert);
        var root = Json();
        var json = AssertableJson.From(root);
        assert(json);
        // Laravel: if (Arr::isAssoc($assert->toArray())) { $assert->interacted(); }. A list or scalar root is not checked.
        if (root is JsonObject && JsonCompare.AsList(root) is null)
            json.Interacted();
        return this;
    }

    /// <summary>
    /// Asserts that the JSON is exactly <paramref name="expected"/> (Laravel's <c>assertExactJson</c>, which compares
    /// <c>json_encode</c> of both sides after sorting object keys): object keys in any order, list order kept, and types
    /// strict, so <c>"1"</c> is not <c>1</c> and <c>1</c> (an integer) is not <c>1.0</c> (a float). See
    /// <c>JsonCompare</c> for the full rules.
    /// </summary>
    public TestResponse AssertExactJson(JsonNode expected)
    {
        var actual = Json();
        Check.That(JsonCompare.Equal(expected, actual, strict: true),
            $"Failed asserting that the response JSON is exactly:\n\n{JsonPath.Show(expected)}\n\nActual:\n\n{JsonPath.Show(actual)}");
        return this;
    }

    /// <summary>Asserts that the JSON is exactly the JSON text <paramref name="expectedJson"/>.</summary>
    public TestResponse AssertExactJson(string expectedJson) => AssertExactJson(JsonNode.Parse(expectedJson)!);

    /// <summary>Asserts the value at a dot path, compared strictly (Laravel's <c>assertJsonPath</c>).</summary>
    public TestResponse AssertJsonPath(string path, JsonNode? expected)
    {
        var json = Json();
        Check.That(JsonPath.Has(json, path), $"Failed asserting that the response JSON has the path [{path}].\n\n{JsonPath.Show(json)}");
        var actual = JsonPath.Get(json, path);
        // Laravel: PHPUnit::assertSame($expect, $this->json($path)), with no key sorting, so object key order counts.
        Check.That(JsonCompare.Equal(expected, actual, strict: true, keyOrder: true), $"Failed asserting that [{path}] is {JsonPath.Show(expected)}: it is {JsonPath.Show(actual)}.");
        return this;
    }

    /// <summary>Asserts that the value at a dot path passes <paramref name="predicate"/> (Laravel's <c>assertJsonPath($path, fn ...)</c>).</summary>
    public TestResponse AssertJsonPath(string path, Func<JsonNode?, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var json = Json();
        Check.That(JsonPath.Has(json, path), $"Failed asserting that the response JSON has the path [{path}].\n\n{JsonPath.Show(json)}");
        var actual = JsonPath.Get(json, path);
        Check.That(predicate(actual), $"Failed asserting that [{path}] passes the callback: it is {JsonPath.Show(actual)}.");
        return this;
    }

    /// <summary>Asserts that a dot path is absent (Laravel's <c>assertJsonMissingPath</c>).</summary>
    public TestResponse AssertJsonMissingPath(string path)
    {
        Check.That(!JsonPath.Has(Json(), path), $"Failed asserting that the response JSON does not have the path [{path}].");
        return this;
    }

    /// <summary>Asserts the number of items at the root or at <paramref name="key"/> (Laravel's <c>assertJsonCount</c>).</summary>
    public TestResponse AssertJsonCount(int count, string? key = null)
    {
        var node = key is null ? Json() : JsonPath.Get(Json(), key);
        var actual = node switch { JsonArray a => a.Count, JsonObject o => o.Count, _ => -1 };
        Check.That(actual == count, key is null
            ? $"Failed to assert that the response count matched the expected {count}: it is {(actual < 0 ? "not a list" : actual)}."
            : $"Failed to assert that the response count of [{key}] matched the expected {count}: it is {(actual < 0 ? "not a list" : actual)}.");
        return this;
    }

    /// <summary>
    /// Asserts that each key and value of <paramref name="fragment"/> appears somewhere in the JSON (Laravel's
    /// <c>assertJsonFragment</c>). As in Laravel, each pair is searched on its own, in any object at any depth; the
    /// pairs need not be in the same object. Values compare with types (<c>"1"</c> is not <c>1</c>), and object key
    /// order and list order are ignored, as Laravel's <c>Arr::sortRecursive</c> ignores them.
    /// </summary>
    public TestResponse AssertJsonFragment(JsonObject fragment)
    {
        var json = Json();
        foreach (var (key, value) in fragment)
            Check.That(JsonCompare.ContainsPair(json, key, value), $"Unable to find JSON fragment:\n\n[{{{JsonCompare.Quote(key)}:{JsonCompare.Canonical(value)}}}]\n\nwithin\n\n{JsonPath.Show(json)}");
        return this;
    }

    /// <summary>
    /// Asserts that no key and value of <paramref name="fragment"/> appears anywhere in the JSON (Laravel's
    /// <c>assertJsonMissing</c>): each pair fails on its own, so <c>AssertJsonMissing({"password": ..., "token": ...})</c>
    /// fails if either leaks.
    /// </summary>
    public TestResponse AssertJsonMissing(JsonObject fragment)
    {
        var json = Json();
        foreach (var (key, value) in fragment)
            Check.That(!JsonCompare.ContainsPair(json, key, value), $"Found unexpected JSON fragment:\n\n[{{{JsonCompare.Quote(key)}:{JsonCompare.Canonical(value)}}}]\n\nwithin\n\n{JsonPath.Show(json)}");
        return this;
    }

    /// <summary>
    /// Asserts that the JSON does not contain every key and value of <paramref name="fragment"/> (Laravel's
    /// <c>assertJsonMissingExact</c>): it passes when at least one pair is absent.
    /// </summary>
    public TestResponse AssertJsonMissingExact(JsonObject fragment)
    {
        var json = Json();
        Check.That(fragment.Any(pair => !JsonCompare.ContainsPair(json, pair.Key, pair.Value)),
            $"Found unexpected JSON fragment:\n\n{JsonPath.Show(fragment)}\n\nwithin\n\n{JsonPath.Show(json)}");
        return this;
    }

    /// <summary>
    /// Asserts the JSON's shape (Laravel's <c>assertJsonStructure</c>). The structure is JSON: a list of keys, where an
    /// object maps a key to its own structure and <c>"*"</c> applies a structure to every item:
    /// <c>["meta", {"data": {"*": ["id", "title"]}}]</c> is Laravel's <c>['meta', 'data' =&gt; ['*' =&gt; ['id', 'title']]]</c>.
    /// </summary>
    public TestResponse AssertJsonStructure(JsonNode structure)
    {
        AssertStructure(structure, Json(), string.Empty);
        return this;
    }

    /// <summary>Asserts the JSON's shape from the JSON text of the structure.</summary>
    public TestResponse AssertJsonStructure(string structureJson) => AssertJsonStructure(JsonNode.Parse(structureJson)!);

    private static void AssertStructure(JsonNode? structure, JsonNode? data, string at)
    {
        switch (structure)
        {
            case JsonArray keys:
                foreach (var item in keys)
                    AssertStructure(item, data, at);
                break;
            case JsonObject nested:
                foreach (var (key, inner) in nested)
                {
                    if (key == "*")
                    {
                        Check.That(data is JsonArray or JsonObject, $"Failed asserting that [{Trim(at)}] is a list to apply the [*] structure to.");
                        var items = data is JsonArray array ? array.ToList() : ((JsonObject)data!).Select(static p => p.Value).ToList();
                        for (var i = 0; i < items.Count; i++)
                            AssertStructure(inner, items[i], $"{at}.{i}");
                        continue;
                    }
                    Check.That(data is JsonObject obj && obj.ContainsKey(key), $"Failed asserting that the response JSON has the key [{Trim($"{at}.{key}")}].");
                    AssertStructure(inner, ((JsonObject)data!)[key], $"{at}.{key}");
                }
                break;
            case JsonValue value:
                var name = value.GetValue<string>();
                Check.That(data is JsonObject o && o.ContainsKey(name), $"Failed asserting that the response JSON has the key [{Trim($"{at}.{name}")}].");
                break;
        }
    }

    private static string Trim(string path) => path.TrimStart('.');

    /// <summary>
    /// Asserts that the JSON, or the value at <paramref name="key"/>, is a list (Laravel's <c>assertJsonIsArray</c>,
    /// which checks that the decoded value re-encodes with <c>[</c>): an array, or an object PHP decodes to a list
    /// (<c>{}</c>, or keys <c>"0"</c>..<c>"n-1"</c>).
    /// </summary>
    public TestResponse AssertJsonIsArray(string? key = null)
    {
        var node = key is null ? Json() : Json(key);
        Check.That(node is JsonArray or JsonObject && JsonCompare.AsList(node) is not null, $"Failed asserting that [{key ?? "the response"}] is a JSON array.");
        return this;
    }

    /// <summary>
    /// Asserts that the JSON, or the value at <paramref name="key"/>, is an object (Laravel's <c>assertJsonIsObject</c>,
    /// which checks that it re-encodes with <c>{</c>): an empty object <c>{}</c> is not one, as PHP decodes it to <c>[]</c>.
    /// </summary>
    public TestResponse AssertJsonIsObject(string? key = null)
    {
        var node = key is null ? Json() : Json(key);
        Check.That(node is JsonObject && JsonCompare.AsList(node) is null, $"Failed asserting that [{key ?? "the response"}] is a JSON object.");
        return this;
    }

    // ---------------------------------------------------------------- validation (JSON)

    private Dictionary<string, string[]> JsonErrors(string responseKey)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (Json(responseKey) is JsonObject obj)
        {
            foreach (var (field, messages) in obj)
            {
                errors[field] = messages switch
                {
                    JsonArray list => list.Select(static m => m?.ToString() ?? string.Empty).ToArray(),
                    null => [],
                    _ => [messages.ToString()],
                };
            }
        }
        return errors;
    }

    /// <summary>Asserts JSON validation errors for every field (Laravel's <c>assertJsonValidationErrors</c>).</summary>
    public TestResponse AssertJsonValidationErrors(params string[] fields) => AssertJsonValidationErrors(fields, "errors");

    /// <summary>Asserts JSON validation errors for every field, read from <paramref name="responseKey"/>.</summary>
    public TestResponse AssertJsonValidationErrors(IEnumerable<string> fields, string responseKey)
    {
        var errors = JsonErrors(responseKey);
        foreach (var field in fields)
            Check.That(errors.ContainsKey(field), $"Failed to find a validation error in the response for key: '{field}'.\n\nResponse has the following JSON validation errors:\n\n{Describe(errors)}");
        return this;
    }

    /// <summary>
    /// Asserts JSON validation errors with messages: each field has a message containing the given text (Laravel's
    /// <c>assertJsonValidationErrors(['field' =&gt; 'message'])</c>).
    /// </summary>
    public TestResponse AssertJsonValidationErrors(IEnumerable<KeyValuePair<string, string>> messages, string responseKey = "errors")
    {
        var errors = JsonErrors(responseKey);
        foreach (var (field, message) in messages)
        {
            Check.That(errors.TryGetValue(field, out var actual), $"Failed to find a validation error in the response for key: '{field}'.\n\n{Describe(errors)}");
            Check.That(actual!.Any(m => m.Contains(message, StringComparison.Ordinal)),
                $"Failed to find a validation error for key and message: '{field}' => '{message}'.\n\nResponse has the following validation errors in the JSON for '{field}':\n\n{string.Join("\n", actual!)}");
        }
        return this;
    }

    /// <summary>Asserts a JSON validation error for one field (Laravel's <c>assertJsonValidationErrorFor</c>).</summary>
    public TestResponse AssertJsonValidationErrorFor(string field, string responseKey = "errors")
        => AssertJsonValidationErrors([field], responseKey);

    /// <summary>
    /// Asserts no JSON validation errors at all, or none for the given fields (Laravel's
    /// <c>assertJsonMissingValidationErrors</c>). An empty body, or JSON with no <c>errors</c> key, passes; a body
    /// that is not JSON fails, as Laravel's <c>json()</c> does.
    /// </summary>
    public TestResponse AssertJsonMissingValidationErrors(params string[] fields)
    {
        if (Content.Length == 0 || Json() is not JsonObject json || json["errors"] is not JsonObject)
            return this;
        var errors = JsonErrors("errors");
        if (fields.Length == 0)
            Check.That(errors.Count == 0, $"Response has unexpected validation errors:\n\n{Describe(errors)}");
        foreach (var field in fields)
            Check.That(!errors.ContainsKey(field), $"Found unexpected validation error for key: '{field}'.");
        return this;
    }

    /// <summary>
    /// Asserts validation errors for the fields, in the JSON when the response is JSON, otherwise in the session
    /// (Laravel's <c>assertInvalid</c>).
    /// </summary>
    public TestResponse AssertInvalid(params string[] fields)
        => IsJsonResponse ? AssertJsonValidationErrors(fields) : AssertSessionHasErrors(fields);

    /// <summary>Asserts validation errors with messages containing the given text, in the JSON or the session (Laravel's <c>assertInvalid([...])</c>).</summary>
    public TestResponse AssertInvalid(IEnumerable<KeyValuePair<string, string>> messages)
    {
        if (IsJsonResponse)
            return AssertJsonValidationErrors(messages);
        var errors = SessionErrors() ?? new Dictionary<string, string[]>();
        foreach (var (field, message) in messages)
        {
            Check.That(errors.TryGetValue(field, out var actual), $"Session missing error: {field}\n\n{Describe(errors)}");
            Check.That(actual!.Any(m => m.Contains(message, StringComparison.Ordinal)), $"Failed to find a validation error for key and message: '{field}' => '{message}'.\n\n{Describe(errors)}");
        }
        return this;
    }

    /// <summary>Asserts no validation errors, or none for the fields, in the JSON or the session (Laravel's <c>assertValid</c>).</summary>
    public TestResponse AssertValid(params string[] fields)
        => IsJsonResponse ? AssertJsonMissingValidationErrors(fields) : AssertSessionDoesntHaveErrors(fields);

    private bool IsJsonResponse
        => (Header("Content-Type") ?? string.Empty).Contains("json", StringComparison.OrdinalIgnoreCase);

    private static string Describe(IReadOnlyDictionary<string, string[]> errors)
        => errors.Count == 0 ? "(none)" : string.Join("\n", errors.Select(static e => $"{e.Key}: {string.Join(" | ", e.Value)}"));
}
