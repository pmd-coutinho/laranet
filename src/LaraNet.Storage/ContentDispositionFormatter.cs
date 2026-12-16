using System.Globalization;
using System.Text;

namespace LaraNet.Storage;

/// <summary>
/// Formats <c>Content-Disposition</c> headers matching Laravel's <c>FilesystemAdapter::fallbackName</c>
/// and Symfony's <c>HeaderUtils::makeDisposition</c>, while preventing HTTP header injection.
/// </summary>
public static partial class ContentDispositionFormatter
{
    public static string Format(string disposition, string filename)
    {
        if (disposition is not ("inline" or "attachment"))
            throw new ArgumentException("The disposition must be either \"inline\" or \"attachment\".", nameof(disposition));

        // Strip CR, LF, NUL and directory separators to prevent header injection and path leaks.
        var cleanName = SanitizeFileName(filename);
        var fallback = FallbackName(cleanName);

        var sb = new StringBuilder();
        sb.Append(disposition);
        sb.Append("; filename=");
        AppendQuotedOrToken(sb, fallback);

        if (!string.Equals(cleanName, fallback, StringComparison.Ordinal))
        {
            sb.Append("; filename*=utf-8''");
            AppendRfc5987(sb, cleanName);
        }

        return sb.ToString();
    }

    /// <summary>Removes CR, LF, NUL and path separators from a filename.</summary>
    public static string SanitizeFileName(string? filename)
    {
        if (string.IsNullOrEmpty(filename))
            return "file";

        // Take only the last segment if any path separator is present.
        var lastSlash = filename.LastIndexOfAny(['/', '\\']);
        var baseName = lastSlash >= 0 ? filename[(lastSlash + 1)..] : filename;

        var sb = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            if (ch is '\r' or '\n' or '\0' || char.IsControl(ch))
                continue;
            sb.Append(ch);
        }

        return sb.Length == 0 ? "file" : sb.ToString();
    }

    /// <summary>
    /// Produces the ASCII fallback matching Laravel's <c>str_replace('%', '', Str::ascii($name))</c>: each character
    /// is transliterated with the table Str::ascii uses (Latin, Greek, Cyrillic and common symbols), printable ASCII is
    /// kept, everything else and <c>%</c> are dropped. An empty result becomes <c>file</c> (Symfony would throw).
    /// </summary>
    internal static string FallbackName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch == '%')
                continue;
            if (ch >= 0x20 && ch <= 0x7E)
                sb.Append(ch);
            else if (AsciiTable.TryGetValue(ch, out var ascii))
                sb.Append(ascii.Replace("%", "", StringComparison.Ordinal));
        }

        return sb.Length == 0 ? "file" : sb.ToString();
    }

    /// <summary>Turns an <c>inline</c> Content-Disposition value into <c>attachment</c>, keeping its parameters.</summary>
    internal static string ForceAttachment(string value)
    {
        if (string.IsNullOrEmpty(value))
            return "attachment";
        var semicolon = value.IndexOf(';');
        return semicolon < 0 ? "attachment" : "attachment" + value[semicolon..];
    }

    // Symfony HeaderUtils::quote: tokens matching ^[\w.!#$%&'*+\-^`|~]+$ (actually Symfony uses ^[a-zA-Z0-9!#$%&'*+\-.^_`|~]+$)
    // are unquoted; anything else is wrapped in double quotes with \ and " escaped.
    private static void AppendQuotedOrToken(StringBuilder sb, string value)
    {
        if (value.Length > 0 && IsHttpToken(value))
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        foreach (var ch in value)
        {
            if (ch is '"' or '\\')
                sb.Append('\\');
            sb.Append(ch);
        }
        sb.Append('"');
    }

    private static bool IsHttpToken(string value)
    {
        foreach (var ch in value)
        {
            if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
                or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~')
                continue;
            return false;
        }
        return true;
    }

    // RFC 5987 / PHP rawurlencode: unreserved characters ALPHA / DIGIT / "-" / "." / "_" / "~" stay literal;
    // every other UTF-8 byte becomes uppercase %XX.
    private static void AppendRfc5987(StringBuilder sb, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        foreach (var b in bytes)
        {
            if (b is (>= (byte)'A' and <= (byte)'Z')
                or (>= (byte)'a' and <= (byte)'z')
                or (>= (byte)'0' and <= (byte)'9')
                or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
    }
}
