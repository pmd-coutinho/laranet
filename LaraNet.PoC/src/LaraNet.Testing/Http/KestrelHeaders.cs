using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace LaraNet.Testing.Http;

/// <summary>Kestrel's header rules and messages (<c>Microsoft.AspNetCore.Server.Kestrel.Core</c>'s <c>CoreStrings</c>).</summary>
internal static class KestrelHeaders
{
    internal const string SynchronousReadsDisallowed = "Synchronous operations are disallowed. Call ReadAsync or set AllowSynchronousIO to true instead.";
    internal const string SynchronousWritesDisallowed = "Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead.";
    internal const string HeadersAreReadOnly = "Headers are read-only, response has already started.";

    /// <summary>Kestrel's <c>ParameterReadOnlyAfterResponseStarted</c>, for <c>StatusCode</c> and <c>ReasonPhrase</c>.</summary>
    internal static string ReadOnlyAfterResponseStarted(string name) => $"{name} cannot be set because the response has already started.";

    /// <summary>
    /// The index of the first character Kestrel rejects, or -1. A value may hold horizontal tab, space and visible ASCII
    /// (RFC 9110 field-vchar, ASCII only, as Kestrel has no <c>ResponseHeaderEncodingSelector</c> by default); a name
    /// must be an RFC 9110 token.
    /// </summary>
    internal static int IndexOfInvalid(string text, bool token)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var valid = token
                ? c is > ' ' and < (char)0x7F && "\"(),/:;<=>?@[\\]{}".IndexOf(c) < 0
                : c == '\t' || c is >= ' ' and < (char)0x7F;
            if (!valid)
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Whether Kestrel accepts a request header (it answers 400 otherwise, as measured on Kestrel 10): the name visible
    /// ASCII with no colon, the value with no NUL, CR or LF. Kestrel takes other control characters and UTF-8.
    /// </summary>
    internal static bool IsValidRequestHeader(string name, string value)
    {
        if (name.Length == 0)
            return false;
        foreach (var c in name)
        {
            if (c is <= ' ' or >= (char)0x7F or ':')
                return false;
        }
        return value.AsSpan().IndexOfAny('\0', '\r', '\n') < 0;
    }

    /// <summary>A request header value as the application gets it from Kestrel: through UTF-8, without the spaces and tabs around it.</summary>
    internal static string AsReceived(string value)
        => System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(value)).Trim(' ', '\t');

    /// <summary>Throws Kestrel's exception for a response header it would refuse to send.</summary>
    internal static void Validate(string name, StringValues values)
    {
        if (string.IsNullOrEmpty(name))
            throw new InvalidOperationException("Header name cannot be a null or empty string.");
        var at = IndexOfInvalid(name, token: true);
        if (at >= 0)
            throw Invalid(name[at]);
        foreach (var value in values)
        {
            if (value is null)
                continue;
            at = IndexOfInvalid(value, token: false);
            if (at >= 0)
                throw Invalid(value[at]);
        }
    }

    private static InvalidOperationException Invalid(char c)
        => new("Invalid non-ASCII or control character in header: " + string.Format(CultureInfo.InvariantCulture, "0x{0:X4}", (ushort)c));
}

/// <summary>
/// The response headers, refusing what Kestrel's <c>HttpResponseHeaders</c> refuses when a header is set: a name that
/// is not a token, or a value with a non-ASCII or control character; and, once the response has started, any change,
/// with Kestrel's message (checked first, as Kestrel does).
/// </summary>
internal sealed class KestrelResponseHeaders(HeaderDictionary inner) : IHeaderDictionary
{
    public StringValues this[string key]
    {
        get => inner[key];
        set
        {
            ThrowIfReadOnly();
            KestrelHeaders.Validate(key, value);
            inner[key] = value;
        }
    }

    StringValues IDictionary<string, StringValues>.this[string key]
    {
        get => inner[key];
        set => this[key] = value;
    }

    public long? ContentLength
    {
        get => inner.ContentLength;
        set
        {
            ThrowIfReadOnly();
            inner.ContentLength = value;
        }
    }

    public ICollection<string> Keys => inner.Keys;
    public ICollection<StringValues> Values => inner.Values;
    public int Count => inner.Count;
    public bool IsReadOnly => inner.IsReadOnly;

    private void ThrowIfReadOnly()
    {
        if (inner.IsReadOnly)
            throw new InvalidOperationException(KestrelHeaders.HeadersAreReadOnly);
    }

    public void Add(string key, StringValues value)
    {
        ThrowIfReadOnly();
        KestrelHeaders.Validate(key, value);
        inner.Add(key, value);
    }

    public void Add(KeyValuePair<string, StringValues> item) => Add(item.Key, item.Value);
    public void Clear()
    {
        ThrowIfReadOnly();
        inner.Clear();
    }

    public bool Contains(KeyValuePair<string, StringValues> item) => inner.Contains(item);
    public bool ContainsKey(string key) => inner.ContainsKey(key);
    public void CopyTo(KeyValuePair<string, StringValues>[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);
    public bool Remove(string key)
    {
        ThrowIfReadOnly();
        return inner.Remove(key);
    }

    public bool Remove(KeyValuePair<string, StringValues> item)
    {
        ThrowIfReadOnly();
        return inner.Remove(item);
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out StringValues value) => inner.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator() => inner.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
}
