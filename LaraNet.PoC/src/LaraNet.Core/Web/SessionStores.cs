using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Web;

/// <summary>
/// Where sessions live. The session cookie carries a reference: <see cref="SaveAsync"/> returns it and
/// <see cref="LoadAsync"/> receives it, after <see cref="StartSession"/> has decrypted it. A server-side store
/// returns the session ID; the cookie store returns the whole session.
/// </summary>
public interface ISessionStore
{
    /// <summary>The session the cookie refers to, or null when it does not exist or has expired in the store.</summary>
    ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct);

    /// <summary>
    /// Saves the session and returns the value for the session cookie. <paramref name="expiresAt"/> is when it goes idle.
    /// <paramref name="exists"/> is true when this request loaded the session from the store under
    /// <see cref="SessionState.Id"/>; false for a new or regenerated ID, which the store inserts. A server-side store
    /// must only update an existing session, never re-create it: when it is gone (logout, regeneration or expiry by
    /// another request while this one ran), return null. The session was revoked and no cookie is sent for it.
    /// </summary>
    ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct);

    /// <summary>Deletes a session ID retired by regeneration or logout. A no-op for the cookie store.</summary>
    ValueTask DestroyAsync(string id, CancellationToken ct);
}

/// <summary>
/// Keeps the whole session in its encrypted cookie (Laravel's <c>cookie</c> driver). Needs no storage, but a cookie
/// is limited to about 4 KB, and logout cannot revoke a copied cookie: it stays valid until its idle or absolute
/// timeout, which the server checks from the timestamps inside it.
/// </summary>
/// <remarks>
/// A session over <see cref="MaxPayloadBytes"/> is trimmed rather than failing the response: first the largest
/// old-input fields of a failed form (the validation errors are kept), then the remembered previous and intended
/// URLs, then the flashed errors. Each trim is logged as a warning. Values the application stored itself are never
/// dropped: when they alone are too large, saving throws. Use a server-side store for forms with long fields.
/// </remarks>
public sealed class CookieSessionStore(ILogger<CookieSessionStore>? logger = null) : ISessionStore
{
    /// <summary>The largest serialized session, before encryption, so the cookie stays under browsers' 4096-byte limit.</summary>
    public const int MaxPayloadBytes = 2800;

    public ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
        => new(SessionSerializer.Deserialize(cookieValue));

    public ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        var json = SessionSerializer.Serialize(state);
        if (json.Length > MaxPayloadBytes)
            json = Trim(state, json.Length);
        return new(json);
    }

    public ValueTask DestroyAsync(string id, CancellationToken ct) => ValueTask.CompletedTask;

    private string Trim(SessionState state, int originalLength)
    {
        var data = new Dictionary<string, string>(state.Data, StringComparer.Ordinal);
        var trimmed = state with { Data = data };
        var dropped = new List<string>();
        var json = SessionSerializer.Serialize(trimmed);

        // 1. Old input, largest field first, so short fields (a title, an email) still refill the form.
        if (data.TryGetValue(Session.OldInputKey, out var oldJson) &&
            JsonSerializer.Deserialize(oldJson, WebJsonContext.Default.DictionaryStringString) is { } old)
        {
            while (json.Length > MaxPayloadBytes && old.Count > 0)
            {
                var largest = old.MaxBy(static pair => pair.Value.Length).Key;
                old.Remove(largest);
                dropped.Add(Session.OldInputKey + "." + largest);
                data[Session.OldInputKey] = JsonSerializer.Serialize(old, WebJsonContext.Default.DictionaryStringString);
                json = SessionSerializer.Serialize(trimmed);
            }
        }

        // 2. Framework values that are only conveniences.
        foreach (var key in DroppableKeys)
        {
            if (json.Length <= MaxPayloadBytes)
                break;
            if (data.Remove(key))
            {
                dropped.Add(key);
                json = SessionSerializer.Serialize(trimmed);
            }
        }

        if (json.Length > MaxPayloadBytes)
            throw new InvalidOperationException(
                $"The session is {json.Length} bytes, more than the cookie store's {MaxPayloadBytes}, even without old input and flashed errors. " +
                "Store less in it, or use a server-side session store.");

        logger?.LogWarning(
            "The session was {Length} bytes, more than the cookie store's {Max}; dropped {Dropped}. Use a server-side session store for large forms.",
            originalLength, MaxPayloadBytes, string.Join(", ", dropped));
        return json;
    }

    private static readonly string[] DroppableKeys = [Session.OldInputKey, Session.PreviousUrlKey, Session.IntendedUrlKey, Session.ErrorsKey];
}

/// <summary>
/// Keeps sessions in process memory (Laravel's <c>array</c> driver, but surviving between requests). For tests and
/// single-instance development: sessions are lost on restart and not shared between instances.
/// </summary>
public sealed class InMemorySessionStore(TimeProvider? time = null) : ISessionStore
{
    private readonly ConcurrentDictionary<string, (SessionState State, DateTimeOffset ExpiresAt)> _sessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public int Count => _sessions.Count;

    public ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
        => new(_sessions.TryGetValue(cookieValue, out var entry) && entry.ExpiresAt > _time.GetUtcNow() ? entry.State : null);

    public ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        // A copy, so a later request cannot change what an earlier one stored.
        var entry = (state with { Data = new Dictionary<string, string>(state.Data, StringComparer.Ordinal) }, expiresAt);
        if (!exists)
            return _sessions.TryAdd(state.Id, entry) ? new(state.Id) : throw new InvalidOperationException("Session ID collision.");

        // Update only what is still there: a session destroyed while this request ran stays destroyed.
        while (_sessions.TryGetValue(state.Id, out var current))
        {
            if (_sessions.TryUpdate(state.Id, entry, current))
                return new(state.Id);
        }
        return new((string?)null);
    }

    public ValueTask DestroyAsync(string id, CancellationToken ct)
    {
        _sessions.TryRemove(id, out _);
        return ValueTask.CompletedTask;
    }
}

/// <summary>JSON for <see cref="SessionState"/>, source-generated, for stores that keep sessions as text.</summary>
public static class SessionSerializer
{
    public static string Serialize(SessionState state) => JsonSerializer.Serialize(state, WebJsonContext.Default.SessionState);

    /// <summary>The state, or null when the text is not a well-formed session.</summary>
    public static SessionState? Deserialize(string json)
    {
        try
        {
            var state = JsonSerializer.Deserialize(json, WebJsonContext.Default.SessionState);
            return state is { Data: not null, FlashNew: not null, FlashOld: not null } && Session.IsWellFormedId(state.Id) ? state : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
