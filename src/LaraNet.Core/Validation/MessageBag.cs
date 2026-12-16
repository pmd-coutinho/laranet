namespace LaraNet.Core.Validation;

/// <summary>Validation messages by attribute, in the order they were added (Laravel's <c>MessageBag</c>).</summary>
public sealed class MessageBag
{
    private readonly Dictionary<string, List<string>> _messages = new(StringComparer.Ordinal);

    /// <summary>True when there are no messages.</summary>
    public bool IsEmpty => _messages.Count == 0;

    /// <summary>The number of messages.</summary>
    public int Count => _messages.Values.Sum(static m => m.Count);

    /// <summary>The attributes with messages, in order.</summary>
    public IEnumerable<string> Keys => _messages.Keys;

    /// <summary>Adds <paramref name="message"/> unless <paramref name="key"/> already has it.</summary>
    public MessageBag Add(string key, string message)
    {
        if (!_messages.TryGetValue(key, out var list))
            _messages[key] = list = [];
        if (!list.Contains(message))
            list.Add(message);
        return this;
    }

    /// <summary>True when <paramref name="key"/> has a message.</summary>
    public bool Has(string key) => _messages.TryGetValue(key, out var list) && list.Count > 0;

    /// <summary>The messages of <paramref name="key"/>; a key with <c>*</c> gathers every matching attribute's.</summary>
    public IReadOnlyList<string> Get(string key)
    {
        if (_messages.TryGetValue(key, out var list))
            return list;
        if (!key.Contains('*'))
            return [];
        var matched = new List<string>();
        foreach (var (attribute, messages) in _messages)
        {
            if (Internal.Arr.StrIs(key, attribute))
                matched.AddRange(messages);
        }
        return matched;
    }

    /// <summary>The first message of <paramref name="key"/>, or of any attribute when null.</summary>
    public string? First(string? key = null)
    {
        if (key is null)
        {
            foreach (var list in _messages.Values)
            {
                if (list.Count > 0)
                    return list[0];
            }
            return null;
        }
        var messages = Get(key);
        return messages.Count > 0 ? messages[0] : null;
    }

    /// <summary>Every message, in order.</summary>
    public IReadOnlyList<string> All() => _messages.Values.SelectMany(static m => m).ToList();

    /// <summary>The messages as LaraNet's error shape: attribute → messages.</summary>
    public Dictionary<string, string[]> ToDictionary()
    {
        var errors = new Dictionary<string, string[]>(_messages.Count, StringComparer.Ordinal);
        foreach (var (key, list) in _messages)
            errors[key] = [.. list];
        return errors;
    }

    internal void Merge(Dictionary<string, string[]>? errors)
    {
        if (errors is null)
            return;
        foreach (var (key, messages) in errors)
        {
            foreach (var message in messages)
                Add(key, message);
        }
    }
}

/// <summary>Read access to the data under validation, with dot paths (Laravel's <c>Fluent</c> in conditional rules).</summary>
public sealed class ValidationInput
{
    internal ValidationInput(ValidationArray data) => Data = data;

    /// <summary>The data.</summary>
    public ValidationArray Data { get; }

    /// <summary>The value at <paramref name="key"/> (dot path), or <paramref name="default"/>.</summary>
    public object? Get(string key, object? @default = null) => Internal.Arr.Get(Data, key, @default);

    /// <summary>The value at <paramref name="key"/>.</summary>
    public object? this[string key] => Get(key);

    /// <summary>True when <paramref name="key"/> is present.</summary>
    public bool Has(string key) => Internal.Arr.Has(Data, key);
}

/// <summary>The input that passed validation (Laravel's <c>ValidatedInput</c>, from <c>safe()</c>).</summary>
public sealed class ValidatedInput
{
    internal ValidatedInput(ValidationArray data) => Data = data;

    /// <summary>The validated data.</summary>
    public ValidationArray Data { get; }

    /// <summary>The value at <paramref name="key"/> (dot path).</summary>
    public object? this[string key] => Internal.Arr.Get(Data, key);

    /// <summary>Only the given keys.</summary>
    public ValidationArray Only(params string[] keys)
    {
        var result = new ValidationArray();
        foreach (var key in keys)
        {
            var value = Internal.Arr.Get(Data, key, Internal.Arr.Missing);
            if (!ReferenceEquals(value, Internal.Arr.Missing))
                Internal.Arr.Set(result, key, value);
        }
        return result;
    }

    /// <summary>Everything but the given keys.</summary>
    public ValidationArray Except(params string[] keys)
    {
        var result = Data.Clone();
        foreach (var key in keys)
            Internal.Arr.Forget(result, key);
        return result;
    }

    /// <summary>True when <paramref name="key"/> was validated and present.</summary>
    public bool Has(string key) => Internal.Arr.Has(Data, key);
}

/// <summary>Thrown by <see cref="Validator.Validate"/> when validation fails (Laravel's <c>ValidationException</c>).</summary>
public sealed class ValidationException : Exception
{
    public ValidationException(Validator validator, string errorBag = "default")
        : base(Summarize(validator.Errors))
    {
        Validator = validator;
        ErrorBag = errorBag;
    }

    /// <summary>The failed validator.</summary>
    public Validator Validator { get; }

    /// <summary>The error bag the messages belong to on a redirect.</summary>
    public string ErrorBag { get; }

    /// <summary>The errors by attribute.</summary>
    public Dictionary<string, string[]> Errors => Validator.Errors.ToDictionary();

    /// <summary><c>ValidationException::summarize</c>: the first message and "(and N more errors)".</summary>
    public static string Summarize(MessageBag errors)
    {
        var all = errors.All();
        if (all.Count == 0)
            return "The given data was invalid.";
        var message = all[0];
        if (all.Count > 1)
            message += $" (and {all.Count - 1} more {(all.Count == 2 ? "error" : "errors")})";
        return message;
    }
}
