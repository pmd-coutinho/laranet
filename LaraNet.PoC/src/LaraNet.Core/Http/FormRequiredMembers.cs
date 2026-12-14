using System.ComponentModel;
using System.Text.Json;

namespace LaraNet.Core.Http;

/// <summary>
/// Used by generated dispatchers. The non-nullable reference-type members of an <see cref="IFormRequest"/> body,
/// checked for null after <see cref="IFormRequest.Validate"/> returns no errors. The JSON names and messages are
/// resolved once, on the first failure, from the serializer options that read the body.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class FormRequiredMembers
{
    private readonly Func<JsonSerializerOptions>? _options;
    private readonly string[] _clrNames;
    private readonly string?[] _jsonNames;
    private Entry[]? _entries;

    /// <param name="options">The options of the body's JsonTypeInfo, or null for the reflection fallback (web defaults).</param>
    /// <param name="clrNames">The members in declaration order.</param>
    /// <param name="jsonNames">Each member's [JsonPropertyName], or null to apply the options' naming policy.</param>
    public FormRequiredMembers(Func<JsonSerializerOptions>? options, string[] clrNames, string?[] jsonNames)
    {
        if (clrNames.Length != jsonNames.Length)
            throw new ArgumentException("Every member needs a JSON name entry.", nameof(jsonNames));
        _options = options;
        _clrNames = clrNames;
        _jsonNames = jsonNames;
    }

    /// <summary>A new error dictionary for one failed request.</summary>
    public Dictionary<string, string[]> CreateErrors() => new(_clrNames.Length, StringComparer.Ordinal);

    /// <summary>
    /// A new error dictionary for one failed request that starts with <paramref name="validateErrors"/> (the errors
    /// <see cref="IFormRequest.Validate"/> returned, copied in their order) when there are any.
    /// </summary>
    public Dictionary<string, string[]> CreateErrors(Dictionary<string, string[]>? validateErrors)
    {
        if (validateErrors is not { Count: > 0 })
            return CreateErrors();
        // Copy: Validate() may return a dictionary it keeps.
        var errors = new Dictionary<string, string[]>(validateErrors.Count + _clrNames.Length, StringComparer.Ordinal);
        foreach (var (key, messages) in validateErrors)
            errors[key] = messages;
        return errors;
    }

    /// <summary>
    /// Add "The {name} field is required." for the member at <paramref name="index"/>, unless the errors already
    /// have that key: Validate()'s message for a key wins.
    /// </summary>
    public void Add(Dictionary<string, string[]> errors, int index)
    {
        var entry = (_entries ??= Resolve())[index];
        errors.TryAdd(entry.Name, entry.Messages);
    }

    /// <summary>The JSON name of the member at <paramref name="index"/>, as the request body spells it.</summary>
    public string JsonName(int index) => (_entries ??= Resolve())[index].Name;

    // The same rule System.Text.Json applies: [JsonPropertyName] wins, then the naming policy, then the CLR name.
    // Racing threads compute identical arrays, so the last write wins harmlessly.
    private Entry[] Resolve()
    {
        var policy = (_options?.Invoke() ?? Request.DefaultJsonOptions).PropertyNamingPolicy;
        var entries = new Entry[_clrNames.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var name = _jsonNames[i] ?? policy?.ConvertName(_clrNames[i]) ?? _clrNames[i];
            entries[i] = new Entry(name, [$"The {name} field is required."]);
        }
        return entries;
    }

    private sealed record Entry(string Name, string[] Messages);
}
