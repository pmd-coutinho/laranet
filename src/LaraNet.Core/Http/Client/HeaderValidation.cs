namespace LaraNet.Core.Http.Client;

/// <summary>
/// Header checks at every point a header enters the client, as PSR-7's <c>MessageTrait::assertHeader</c> and
/// <c>assertValue</c> do for Guzzle. A name must be an RFC 7230 token; a value may hold no control character but a
/// horizontal tab. Anything else throws <see cref="ArgumentException"/>, so a value with CR or LF can never start a new
/// header line or a second request, and a bad name is never dropped silently.
/// </summary>
internal static class HeaderValidation
{
    /// <summary>Throws unless <paramref name="name"/> is a token and <paramref name="value"/> has no control characters.</summary>
    public static void Check(string name, string value)
    {
        CheckName(name);
        CheckValue(name, value);
    }

    /// <summary>Throws unless <paramref name="name"/> is an RFC 7230 token (Guzzle's <c>^[a-zA-Z0-9'`#$%&amp;*+.^_|~!-]+$</c>).</summary>
    public static void CheckName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0)
            throw new ArgumentException("A header name must not be empty.", nameof(name));
        foreach (var c in name)
        {
            if (!IsTokenChar(c))
                throw new ArgumentException($"\"{Printable(name)}\" is not a valid header name: a name must be an RFC 7230 token.", nameof(name));
        }
    }

    /// <summary>Throws when <paramref name="value"/> holds CR, LF, NUL or another control character (a tab is allowed).</summary>
    public static void CheckValue(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        foreach (var c in value)
        {
            if ((c < 0x20 && c != '\t') || c == 0x7F)
                throw new ArgumentException($"The value of the \"{Printable(name)}\" header holds a control character (CR, LF, NUL or similar), which a header value may not contain.", nameof(value));
        }
    }

    /// <summary>
    /// A text that goes inside a header the client writes itself (a multipart part's name or file name, a cookie):
    /// no control characters, and none of <paramref name="forbidden"/>.
    /// </summary>
    public static void CheckText(string what, string text, string forbidden = "")
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var c in text)
        {
            if ((c < 0x20 && c != '\t') || c == 0x7F || forbidden.Contains(c, StringComparison.Ordinal))
                throw new ArgumentException($"The {what} holds a character it may not contain (a control character{(forbidden.Length > 0 ? " or one of " + forbidden : string.Empty)}).", what);
        }
    }

    private static bool IsTokenChar(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
            or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    // The name or value as it can be shown in a message: control characters become \xNN.
    private static string Printable(string text)
    {
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, 80));
        foreach (var c in text.Length > 80 ? text[..80] : text)
            builder.Append(c < 0x20 || c == 0x7F ? $"\\x{(int)c:X2}" : c.ToString());
        return builder.ToString();
    }
}
