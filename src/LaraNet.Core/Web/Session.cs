using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Http;

namespace LaraNet.Core.Web;

/// <summary>
/// What a session store keeps: the values, the flash bookkeeping and two timestamps (Unix milliseconds).
/// <see cref="CreatedAt"/> enforces the absolute timeout, <see cref="LastActivity"/> the idle timeout.
/// </summary>
public sealed record SessionState(
    string Id,
    Dictionary<string, string> Data,
    string[] FlashNew,
    string[] FlashOld,
    long CreatedAt,
    long LastActivity);

/// <summary>
/// One browser session, Laravel-style: values, flash data that lives for the next request, a CSRF token, and ID
/// regeneration. Values are kept as text: <see cref="Put(string, string)"/> stores a string as it is, and M25's typed
/// overloads store any other value as JSON through a source-generated context (see <c>Session.Values.cs</c>).
/// Get it with <c>request.Session()</c> on a web route.
/// </summary>
public sealed partial class Session
{
    internal const string TokenKey = "_token";
    internal const string ErrorsKey = "errors";
    internal const string ErrorBagKey = "_error_bag";
    internal const string OldInputKey = "_old_input";
    internal const string PreviousUrlKey = "_previous.url";
    internal const string IntendedUrlKey = "url.intended";

    private readonly Dictionary<string, string> _data;
    private readonly HashSet<string> _flashNew;
    private HashSet<string> _flashOld;
    private Dictionary<string, string[]>? _errors;
    private Dictionary<string, string>? _oldInput;

    internal Session(SessionState? state, DateTimeOffset now)
    {
        if (state is null)
        {
            Id = NewId();
            _data = new Dictionary<string, string>(StringComparer.Ordinal);
            _flashNew = new HashSet<string>(StringComparer.Ordinal);
            _flashOld = new HashSet<string>(StringComparer.Ordinal);
            CreatedAt = now;
            IsNew = true;
        }
        else
        {
            Id = state.Id;
            _data = new Dictionary<string, string>(state.Data, StringComparer.Ordinal);
            _flashNew = new HashSet<string>(state.FlashNew, StringComparer.Ordinal);
            _flashOld = new HashSet<string>(state.FlashOld, StringComparer.Ordinal);
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(state.CreatedAt);
        }
        if (!_data.ContainsKey(TokenKey))
            _data[TokenKey] = NewId();
    }

    /// <summary>The session ID. Changes on <see cref="Regenerate"/>; never trust one the browser chose.</summary>
    public string Id { get; private set; }

    /// <summary>True when the request brought no valid session, so this one was started for it.</summary>
    public bool IsNew { get; }

    /// <summary>When this session (not its current ID) started. Regeneration keeps it: the absolute timeout still applies.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>True while the session still has the ID this request loaded from the store: saving updates it, never re-creates it.</summary>
    internal bool ExistsInStore => !IsNew && RetiredIds is null;

    /// <summary>The IDs this request retired. The store deletes them when the session is saved.</summary>
    internal List<string>? RetiredIds { get; private set; }

    /// <summary>The CSRF token forms send back as <c>_token</c>.</summary>
    public string Token => _data[TokenKey];

    public string? Get(string key) => _data.TryGetValue(key, out var value) ? value : null;

    public bool Has(string key) => _data.ContainsKey(key);

    public void Put(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        _data[key] = value;
    }

    public void Remove(string key)
    {
        if (key == TokenKey)
            throw new ArgumentException("Use RegenerateToken() to replace the CSRF token.", nameof(key));
        _data.Remove(key);
    }

    /// <summary>Reads and removes a value.</summary>
    public string? Pull(string key)
    {
        var value = Get(key);
        if (value is not null)
            Remove(key);
        return value;
    }

    /// <summary>Stores a value for this request and the next one, like Laravel's <c>session()-&gt;flash()</c>.</summary>
    public void Flash(string key, string value)
    {
        Put(key, value);
        _flashNew.Add(key);
        _flashOld.Remove(key);
    }

    /// <summary>Stores a value for this request only (<c>session()-&gt;now()</c>).</summary>
    public void Now(string key, string value)
    {
        Put(key, value);
        _flashOld.Add(key);
    }

    /// <summary>Keeps every flashed value for one more request.</summary>
    public void Reflash()
    {
        _flashNew.UnionWith(_flashOld);
        _flashOld.Clear();
    }

    /// <summary>
    /// Gives the session a new ID and a new CSRF token, keeping its values. Call it when privileges change, at
    /// login above all: an ID an attacker planted before login is useless after it (session fixation).
    /// </summary>
    public void Regenerate()
    {
        // Only the ID the request arrived with is stored. An ID issued earlier in this request never was.
        if (!IsNew && RetiredIds is null)
            RetiredIds = [Id];
        Id = NewId();
        RegenerateToken();
    }

    /// <summary>Removes every value and regenerates the ID and token. Use it at logout.</summary>
    public void Invalidate()
    {
        _data.Clear();
        _flashNew.Clear();
        _flashOld.Clear();
        _errors = null;
        _oldInput = null;
        Regenerate();
    }

    /// <summary>Issues a new CSRF token. Forms rendered with the old one get 419.</summary>
    public void RegenerateToken() => _data[TokenKey] = NewId();

    /// <summary>The validation errors flashed by the last failed form, by field. Empty when there are none.</summary>
    public IReadOnlyDictionary<string, string[]> Errors
        => _errors ??= Get(ErrorsKey) is { } json
            ? JsonSerializer.Deserialize(json, WebJsonContext.Default.DictionaryStringStringArray) ?? new()
            : new Dictionary<string, string[]>();

    /// <summary>A value the last failed form submitted, to fill the form again. Null when there is none.</summary>
    public string? Old(string field)
    {
        _oldInput ??= Get(OldInputKey) is { } json
            ? JsonSerializer.Deserialize(json, WebJsonContext.Default.DictionaryStringString) ?? new()
            : new Dictionary<string, string>();
        return _oldInput.TryGetValue(field, out var value) ? value : null;
    }

    internal void FlashErrors(Dictionary<string, string[]> errors, string bag = "default")
    {
        Flash(ErrorsKey, JsonSerializer.Serialize(errors, WebJsonContext.Default.DictionaryStringStringArray));
        if (!string.IsNullOrEmpty(bag) && !string.Equals(bag, "default", StringComparison.Ordinal))
            Flash(ErrorBagKey, bag);
        else
        {
            Remove(ErrorBagKey);
            _flashNew.Remove(ErrorBagKey);
            _flashOld.Remove(ErrorBagKey);
        }
        _errors = null;
    }

    internal string? ErrorBag => Get(ErrorBagKey);

    internal void FlashInput(Dictionary<string, string> input)
    {
        Flash(OldInputKey, JsonSerializer.Serialize(input, WebJsonContext.Default.DictionaryStringString));
        _oldInput = null;
    }

    /// <summary>Ages flash data (Laravel's <c>ageFlashData</c>) and returns what the store keeps.</summary>
    internal SessionState ToState(DateTimeOffset now)
    {
        foreach (var key in _flashOld)
            _data.Remove(key);
        _flashOld = new HashSet<string>(_flashNew, StringComparer.Ordinal);
        _flashNew.Clear();
        return new SessionState(Id, _data, [], [.. _flashOld], CreatedAt.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds());
    }

    /// <summary>256 random bits, base64url: 43 characters.</summary>
    internal static string NewId()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>A plausible ID: 43 base64url characters. Anything else is not looked up.</summary>
    internal static bool IsWellFormedId(string? id)
    {
        if (id is not { Length: 43 })
            return false;
        foreach (var c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                return false;
        }
        return true;
    }
}

[JsonSerializable(typeof(SessionState))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, ViteChunk>))]
internal sealed partial class WebJsonContext : JsonSerializerContext;

/// <summary>Accessors for the session and flashed form state on a web route.</summary>
public static class SessionRequestExtensions
{
    /// <summary>The session. Throws on an API route, which has none.</summary>
    public static Session Session(this Request request)
        => Cookies.WebState(request).Session ?? throw new InvalidOperationException("The session has not started.");

    /// <summary>True on a route mapped inside <c>router.Web()</c>.</summary>
    public static bool IsWeb(this Request request) => request.WebState is not null;

    /// <summary>The value a failed form submitted for <paramref name="field"/>, or <paramref name="fallback"/>.</summary>
    public static string? Old(this Request request, string field, string? fallback = null)
        => request.Session().Old(field) ?? fallback;

    /// <summary>The validation errors flashed by the last failed form.</summary>
    public static IReadOnlyDictionary<string, string[]> Errors(this Request request) => request.Session().Errors;

    /// <summary>The first error for <paramref name="field"/>, or null.</summary>
    public static string? Error(this Request request, string field)
        => request.Session().Errors.TryGetValue(field, out var messages) && messages.Length > 0 ? messages[0] : null;
}
