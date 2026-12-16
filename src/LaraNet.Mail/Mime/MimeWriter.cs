// Header encoding ported from Symfony Mime (symfony/mime), MIT License, Copyright (c) 2010-present Fabien Potencier:
// ParameterizedHeader and Rfc2231Encoder.
// See THIRD-PARTY-NOTICES.md.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Mail.Mime;

/// <summary>
/// Writes a <see cref="MimeMessage"/> as an RFC 5322 message with the structure Symfony Mime gives an <c>Email</c>:
/// <c>multipart/mixed</c> (attachments) around <c>multipart/related</c> (inline parts) around
/// <c>multipart/alternative</c> (text and HTML), each level only when needed. Text parts are quoted-printable in
/// UTF-8, files base64, and non-ASCII header text RFC 2047 encoded words.
/// </summary>
public static class MimeWriter
{
    private const string Crlf = "\r\n";

    /// <summary>The message as bytes, ready for SMTP <c>DATA</c> (before dot-stuffing).</summary>
    public static byte[] Write(MimeMessage message, TimeProvider? time = null)
        => Encoding.ASCII.GetBytes(ToString(message, time));

    /// <summary>The message as text (all of it is ASCII).</summary>
    public static string ToString(MimeMessage message, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.From.Count == 0 && message.Sender is null)
            throw new InvalidOperationException("An email must have a \"From\" or a \"Sender\" header.");
        if (message.To.Count + message.Cc.Count + message.Bcc.Count == 0)
            throw new InvalidOperationException("An email must have a \"To\", \"Cc\", or \"Bcc\" header.");
        if (message.TextBody is null && message.HtmlBody is null && message.Parts.Count == 0)
            throw new InvalidOperationException("A message must have a text or an HTML part or attachments.");

        var builder = new StringBuilder(1024);
        var date = message.Date ?? (time ?? TimeProvider.System).GetUtcNow();
        message.MessageId ??= GenerateMessageId(message);

        Header(builder, "Date", date.ToString("ddd, dd MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture) + Offset(date.Offset));
        if (message.From.Count > 0)
            AddressHeader(builder, "From", message.From);
        if (message.Sender is { } sender)
            AddressHeader(builder, "Sender", [sender]);
        if (message.ReplyTo.Count > 0)
            AddressHeader(builder, "Reply-To", message.ReplyTo);
        if (message.To.Count > 0)
            AddressHeader(builder, "To", message.To);
        if (message.Cc.Count > 0)
            AddressHeader(builder, "Cc", message.Cc);
        if (message.Subject is { } subject)
            UnstructuredHeader(builder, "Subject", subject);
        Header(builder, "Message-ID", "<" + message.MessageId + ">");
        if (message.Priority is { } priority)
            Header(builder, "X-Priority", PriorityText(priority));
        foreach (var header in message.Headers)
            UnstructuredHeader(builder, header.Key, header.Value);
        Header(builder, "MIME-Version", "1.0");

        WriteBody(builder, message);
        return builder.ToString();
    }

    /// <summary>Symfony's <c>X-Priority</c> values.</summary>
    public static string PriorityText(int priority) => Math.Clamp(priority, 1, 5) switch
    {
        1 => "1 (Highest)",
        2 => "2 (High)",
        3 => "3 (Normal)",
        4 => "4 (Low)",
        _ => "5 (Lowest)",
    };

    private static string Offset(TimeSpan offset)
        => (offset < TimeSpan.Zero ? "-" : "+") + Math.Abs(offset.Hours).ToString("00", CultureInfo.InvariantCulture) + Math.Abs(offset.Minutes).ToString("00", CultureInfo.InvariantCulture);

    private static string GenerateMessageId(MimeMessage message)
    {
        var address = message.Sender ?? message.From[0];
        var domain = address.EncodedEmail[(address.EncodedEmail.LastIndexOf('@') + 1)..];
        return Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + "@" + domain;
    }

    private static void WriteBody(StringBuilder builder, MimeMessage message)
    {
        var inline = message.Parts.Where(static p => p.Inline).ToList();
        var attachments = message.Parts.Where(static p => !p.Inline).ToList();

        Action<StringBuilder> alternative;
        if (message.TextBody is not null && message.HtmlBody is not null)
            alternative = b => Multipart(b, "alternative", [x => TextPart(x, "plain", message.TextBody), x => TextPart(x, "html", message.HtmlBody)]);
        else if (message.HtmlBody is not null)
            alternative = b => TextPart(b, "html", message.HtmlBody);
        else if (message.TextBody is not null)
            alternative = b => TextPart(b, "plain", message.TextBody);
        else
            alternative = null!;

        Action<StringBuilder>? related = alternative;
        if (inline.Count > 0 && alternative is not null)
        {
            var parts = new List<Action<StringBuilder>> { alternative };
            parts.AddRange(inline.Select(static p => (Action<StringBuilder>)(b => FilePart(b, p))));
            related = b => Multipart(b, "related", parts);
        }
        else if (alternative is null)
        {
            related = null;
            attachments = [.. inline, .. attachments];
        }

        if (attachments.Count > 0)
        {
            var parts = new List<Action<StringBuilder>>();
            if (related is not null)
                parts.Add(related);
            parts.AddRange(attachments.Select(static p => (Action<StringBuilder>)(b => FilePart(b, p))));
            Multipart(builder, "mixed", parts);
            return;
        }
        related!(builder);
    }

    private static void Multipart(StringBuilder builder, string subtype, List<Action<StringBuilder>> parts)
    {
        var boundary = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        Header(builder, "Content-Type", $"multipart/{subtype}; boundary={boundary}");
        builder.Append(Crlf);
        foreach (var part in parts)
        {
            builder.Append("--").Append(boundary).Append(Crlf);
            part(builder);
            builder.Append(Crlf);
        }
        builder.Append("--").Append(boundary).Append("--").Append(Crlf);
    }

    private static void TextPart(StringBuilder builder, string subtype, string text)
    {
        Header(builder, "Content-Type", $"text/{subtype}; charset=utf-8");
        Header(builder, "Content-Transfer-Encoding", "quoted-printable");
        builder.Append(Crlf);
        builder.Append(QuotedPrintable(text));
    }

    private static void FilePart(StringBuilder builder, MimePart part)
    {
        // As Symfony's DataPart: Content-Type gets a name parameter, Content-Disposition name and filename.
        Header(builder, "Content-Type", $"{MimeRules.ContentType(part.ContentType, nameof(part))}; {Parameter("name", part.FileName)}");
        Header(builder, "Content-Transfer-Encoding", "base64");
        Header(builder, "Content-Disposition", $"{(part.Inline ? "inline" : "attachment")}; {Parameter("name", part.FileName)};" + Crlf + $" {Parameter("filename", part.FileName)}");
        if (part.ContentId is { } id)
            Header(builder, "Content-ID", "<" + MimeRules.Identifier(id, nameof(part)) + ">");
        builder.Append(Crlf);
        var base64 = Convert.ToBase64String(part.Body.Span);
        for (var i = 0; i < base64.Length; i += 76)
            builder.Append(base64, i, Math.Min(76, base64.Length - i)).Append(Crlf);
    }

    private const int MaxLineLength = 76;

    /// <summary>
    /// A header parameter as Symfony's <c>ParameterizedHeader::createParameter</c> writes it with its RFC 2231
    /// encoder: a token as is; printable ASCII quoted; anything else (non-ASCII, control characters) as
    /// <c>name*=utf-8''percent-encoded</c>; and a value too long for one line split into <c>name*0*=</c>,
    /// <c>name*1*=</c>... continuations. Characters are never split across continuations.
    /// </summary>
    internal static string Parameter(string name, string value)
    {
        var maxValueLength = MaxLineLength - (name + "=*N\"\";").Length - 1;
        var firstLineOffset = 0;
        var encoded = false;
        if (!IsSymfonyToken(value) && !value.All(static c => c >= ' ' && c <= '~'))
        {
            encoded = true;
            maxValueLength = MaxLineLength - (name + "*N*=\"\";").Length - 1;
            firstLineOffset = "utf-8''".Length;
        }
        List<string> lines = [value];
        if (encoded || value.Length > maxValueLength)
            lines = Rfc2231(value, firstLineOffset, maxValueLength);
        if (lines.Count > 1)
            return string.Join(";" + Crlf + " ", lines.Select((line, i) => name + "*" + i.ToString(CultureInfo.InvariantCulture) + EndOfParameterValue(line, true, i == 0)));
        return name + EndOfParameterValue(lines[0], encoded, true);
    }

    private static string EndOfParameterValue(string value, bool encoded, bool firstLine)
    {
        if (!IsSymfonyToken(value))
            value = "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        return (encoded ? (firstLine ? "*=utf-8''" : "*=") : "=") + value;
    }

    /// <summary>Symfony's <c>ParameterizedHeader::TOKEN_REGEX</c>.</summary>
    private static bool IsSymfonyToken(string value)
        => value.Length > 0 && value.All(static c => c == 0x21 || (c >= 0x23 && c <= 0x27) || c == 0x2A || c == 0x2B || c == 0x2D || c == 0x2E
            || (c >= 0x30 && c <= 0x39) || (c >= 0x41 && c <= 0x5A) || (c >= 0x5E && c <= 0x7E));

    /// <summary>Symfony's <c>Rfc2231Encoder::encodeString</c>: <c>rawurlencode</c> per character, in lines.</summary>
    private static List<string> Rfc2231(string value, int firstLineOffset, int maxLineLength)
    {
        var lines = new List<string> { string.Empty };
        var current = new StringBuilder();
        var thisLineLength = maxLineLength - firstLineOffset;
        var elements = StringInfo.GetTextElementEnumerator(value);
        while (elements.MoveNext())
        {
            var encoded = RawUrlEncode((string)elements.Current);
            if (current.Length > 0 && current.Length + encoded.Length > thisLineLength)
            {
                lines[^1] = current.ToString();
                lines.Add(string.Empty);
                current.Clear();
                thisLineLength = maxLineLength;
            }
            current.Append(encoded);
        }
        lines[^1] = current.ToString();
        return lines;
    }

    /// <summary>PHP's <c>rawurlencode</c>: everything but <c>A-Za-z0-9-_.~</c> as <c>%XX</c> of its UTF-8 bytes.</summary>
    private static string RawUrlEncode(string text)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                builder.Append((char)b);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    // ------------------------------------------------------------------------------------------- headers

    private static void Header(StringBuilder builder, string name, string value)
        => builder.Append(name).Append(": ").Append(value).Append(Crlf);

    private static void AddressHeader(StringBuilder builder, string name, IReadOnlyList<Address> addresses)
    {
        builder.Append(name).Append(": ");
        var lineLength = name.Length + 2;
        for (var i = 0; i < addresses.Count; i++)
        {
            var text = FormatAddress(addresses[i]);
            var firstLine = text.IndexOf('\r') is var cr and >= 0 ? cr : text.Length;
            if (i > 0)
            {
                builder.Append(',');
                lineLength++;
                if (lineLength + 1 + firstLine > 78)
                {
                    builder.Append(Crlf);
                    lineLength = 0;
                }
                builder.Append(' ');
                lineLength++;
            }
            builder.Append(text);
            lineLength = text.LastIndexOf('\n') is var lf and >= 0 ? text.Length - lf - 1 : lineLength + text.Length;
        }
        builder.Append(Crlf);
    }

    /// <summary>
    /// An address as a header writes it: <c>Name &lt;email&gt;</c>, with the name quoted or encoded as needed. A long
    /// name is folded (CRLF and a space) so no header line passes 998 octets, as Symfony folds its phrases.
    /// </summary>
    public static string FormatAddress(Address address)
    {
        if (address.Name is null)
            return address.EncodedEmail;
        return Phrase(address.Name) + " <" + address.EncodedEmail + ">";
    }

    private static string Phrase(string name)
    {
        // An ASCII word that cannot fit a line, however the phrase is folded, goes out as encoded words instead.
        if (name.All(static c => c >= ' ' && c < 127) && name.Split(' ').All(static word => word.Length <= 900))
        {
            var phrase = name.All(static c => char.IsAsciiLetterOrDigit(c) || c == ' ' || "!#$%&'*+-/=?^_`{|}~".IndexOf(c) >= 0)
                ? name
                : "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            if (phrase.Length <= 70)
                return phrase;
            // Folding white space is allowed between the words of a phrase and inside a quoted string (RFC 5322 3.2.2, 3.2.4).
            var builder = new StringBuilder(phrase.Length + 16);
            Fold(builder, 0, phrase);
            return builder.ToString();
        }
        return string.Join(Crlf + " ", EncodedWords(name));
    }

    private static void UnstructuredHeader(StringBuilder builder, string name, string value)
    {
        // A word too long to fold (RFC 5322 2.1.1 caps a line at 998 octets) goes out as encoded words instead.
        if (value.All(static c => c >= ' ' && c < 127 || c == '\t') && value.Split(' ').All(word => name.Length + 2 + word.Length <= 998))
        {
            builder.Append(name).Append(": ");
            Fold(builder, name.Length + 2, value);
            builder.Append(Crlf);
            return;
        }
        builder.Append(name).Append(": ").Append(string.Join(Crlf + " ", EncodedWords(value))).Append(Crlf);
    }

    /// <summary>Folds ASCII header text at spaces so lines stay within 78 characters where possible.</summary>
    private static void Fold(StringBuilder builder, int used, string value)
    {
        var words = value.Split(' ');
        var line = used;
        for (var i = 0; i < words.Length; i++)
        {
            if (i > 0)
            {
                if (line + 1 + words[i].Length > 78 && line > 1)
                {
                    builder.Append(Crlf).Append(' ');
                    line = 1;
                }
                else
                {
                    builder.Append(' ');
                    line++;
                }
            }
            builder.Append(words[i]);
            line += words[i].Length;
        }
    }

    /// <summary>RFC 2047 "Q" encoded words of at most 75 characters, never splitting a character.</summary>
    internal static List<string> EncodedWords(string text)
    {
        const string prefix = "=?utf-8?Q?";
        const string suffix = "?=";
        var words = new List<string>();
        var current = new StringBuilder(prefix);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = (string)enumerator.Current;
            var encoded = new StringBuilder();
            foreach (var b in Encoding.UTF8.GetBytes(element))
            {
                var c = (char)b;
                if (c == ' ')
                    encoded.Append('_');
                else if (char.IsAsciiLetterOrDigit(c) || "!*+-/".IndexOf(c) >= 0)
                    encoded.Append(c);
                else
                    encoded.Append('=').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
            if (current.Length + encoded.Length + suffix.Length > 75 && current.Length > prefix.Length)
            {
                words.Add(current.Append(suffix).ToString());
                current.Clear().Append(prefix);
            }
            current.Append(encoded);
        }
        words.Add(current.Append(suffix).ToString());
        return words;
    }

    // ------------------------------------------------------------------------------------------- bodies

    /// <summary>RFC 2045 quoted-printable of UTF-8 text, with CRLF line breaks and soft breaks within 76 characters.</summary>
    public static string QuotedPrintable(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var output = new StringBuilder(normalized.Length + normalized.Length / 8 + 8);
        var lines = normalized.Split('\n');
        for (var l = 0; l < lines.Length; l++)
        {
            var bytes = Encoding.UTF8.GetBytes(lines[l]);
            var lineLength = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                var last = i == bytes.Length - 1;
                string token;
                if ((b == ' ' || b == '\t') && last)
                    token = "=" + b.ToString("X2", CultureInfo.InvariantCulture);
                else if ((b >= 33 && b <= 126 && b != '=') || b == ' ' || b == '\t')
                    token = ((char)b).ToString();
                else
                    token = "=" + b.ToString("X2", CultureInfo.InvariantCulture);
                if (lineLength + token.Length > 75)
                {
                    output.Append('=').Append(Crlf);
                    lineLength = 0;
                }
                output.Append(token);
                lineLength += token.Length;
            }
            if (l < lines.Length - 1)
                output.Append(Crlf);
        }
        return output.ToString();
    }
}
