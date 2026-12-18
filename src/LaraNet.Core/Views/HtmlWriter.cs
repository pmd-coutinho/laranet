using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LaraNet.Core.Views;

/// <summary>
/// Writes a template's output as UTF-8 into the current target: the response's <c>PipeWriter</c>, or a pooled
/// buffer while a <c>@push</c> is captured or after a <c>@stack</c> placeholder. Generated templates call it;
/// application code normally does not.
/// </summary>
/// <remarks>
/// <c>{{ }}</c> compiles to <see cref="Write(string?)"/> and the other <c>Write</c> overloads, which HTML-encode.
/// Between a tag's attributes it compiles to <see cref="WriteAttributes(AttributeBag?)"/>, which accepts only an
/// <see cref="AttributeBag"/>. <c>{!! !!}</c> compiles to <see cref="WriteRaw(string?)"/>, the only raw path a
/// template has: the generator rejects template code that names the generated locals, so a template cannot call
/// <c>WriteRaw</c> itself. Values of the engine's own HTML types (<see cref="Slot"/>, <see cref="AttributeBag"/>)
/// are written as HTML because the engine built them from encoded template output.
/// </remarks>
public sealed class HtmlWriter
{
    // Formatted values longer than this fall back to ToString().
    private const int FormatBufferSize = 128;
    // Strings are transcoded in chunks so GetSpan never asks for more than a few KiB.
    private const int ChunkChars = 2048;

    private static readonly SearchValues<char> HtmlSpecialChars = SearchValues.Create("&<>\"'");
    private static readonly SearchValues<byte> HtmlSpecialBytes = SearchValues.Create("&<>\"'"u8);
    private static readonly JsonWriterOptions ScriptSafeJson = new() { Encoder = JavaScriptEncoder.Default };

    internal IBufferWriter<byte> Target;

    // > 0 while markup from another template or section (@yield, @include, @parent, a slot) is written into a
    // quoted attribute value. That markup was checked as text, so here every write except WriteRaw ({!! !!}) is
    // HTML-encoded for the attribute: template text, values, @json. The helpers that write attribute syntax throw.
    private int _attributeDepth;

    // M18: Laravel's Markdown::withSecuredEncoding(). While a Markdown mail's HTML renders, echoed strings also get
    // '\', '[' and ']' backslash-escaped, so data cannot add Markdown links. Read once when a writer is made, so
    // other views pay nothing.
    [ThreadStatic]
    internal static bool SecuredMarkdownEncoding;

    private bool _securedMarkdown;

    internal HtmlWriter(IBufferWriter<byte> target)
    {
        Target = target;
        _securedMarkdown = SecuredMarkdownEncoding;
    }

    /// <summary>
    /// Writes template text exactly as it appears in the template; in attribute-value mode it is HTML-encoded, so
    /// markup inserted into an attribute (its tags and quotes) stays inside the attribute as text.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteLiteral(ReadOnlySpan<byte> utf8)
    {
        if (_attributeDepth > 0)
            WriteEncodedUtf8(utf8);
        else
            Target.WriteBytes(utf8);
    }

    /// <summary>True while inserted markup is written into a quoted attribute value.</summary>
    internal bool InAttributeValue => _attributeDepth > 0;

    /// <summary>
    /// The attribute-value nesting depth. <see cref="ViewContext"/> sets it to 0 while a <c>@push</c> captures, because
    /// pushed content is written where the stack is, not into the attribute, and restores it at <c>@endpush</c>.
    /// </summary>
    internal int AttributeDepth
    {
        get => _attributeDepth;
        set => _attributeDepth = value;
    }

    /// <summary>Called by generated code before @yield, @include, @parent or @show inside a quoted attribute value.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void BeginAttributeValue() => _attributeDepth++;

    /// <summary>
    /// Called by generated code after the directive that <see cref="BeginAttributeValue"/> preceded, in a
    /// <c>finally</c>, so an exception never leaves the writer in attribute-value mode.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void EndAttributeValue()
    {
        if (_attributeDepth > 0)
            _attributeDepth--;
    }

    /// <summary><c>{{ }}</c> inside a quoted attribute value: a string, encoded.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributeValue(string? value) => Write(value);

    /// <summary><c>{{ }}</c> inside a quoted attribute value: a number.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributeValue(int value) => Write(value);

    /// <summary><c>{{ }}</c> inside a quoted attribute value: a number.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributeValue(long value) => Write(value);

    /// <summary><c>{{ }}</c> inside a quoted attribute value: <c>true</c> or <c>false</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributeValue(bool value) => Write(value);

    /// <summary>
    /// <c>{{ }}</c> inside a quoted attribute value. A <see cref="Slot"/> renders in attribute-value mode (its
    /// <c>@json</c> is HTML-encoded); any other value is encoded as by <see cref="Write{T}(T)"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributeValue<T>(T value)
    {
        if (value is not HtmlContent)
        {
            Write(value);
            return;
        }
        _attributeDepth++;
        try
        {
            Write(value);
        }
        finally
        {
            _attributeDepth--;
        }
    }

    /// <summary>Writes a string HTML-encoded. Null writes nothing.</summary>
    public void Write(string? value)
    {
        if (value is null)
            return;
        Write(value.AsSpan());
    }

    internal void Write(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return;
        if (_securedMarkdown)
        {
            WriteMarkdownSecured(span);
            return;
        }
        while (!span.IsEmpty)
        {
            var special = span.IndexOfAny(HtmlSpecialChars);
            var safe = special < 0 ? span : span[..special];
            WriteUtf8(safe);
            if (special < 0)
                return;
            WriteEntity(span[special]);
            span = span[(special + 1)..];
        }
    }

    private void WriteMarkdownSecured(ReadOnlySpan<char> value)
    {
        var escaped = new System.Text.StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '\\' or '[' or ']')
                escaped.Append('\\');
            escaped.Append(c);
        }
        _securedMarkdown = false;
        try
        {
            Write(escaped.ToString());
        }
        finally
        {
            _securedMarkdown = true;
        }
    }

    /// <summary>Writes a number. Digits need no encoding.</summary>
    public void Write(int value) => WriteFormatted(value);

    /// <summary>Writes a number. Digits need no encoding.</summary>
    public void Write(long value) => WriteFormatted(value);

    /// <summary>Writes <c>true</c> or <c>false</c>.</summary>
    public void Write(bool value) => Target.WriteBytes(value ? "true"u8 : "false"u8);

    /// <summary>
    /// Writes any other value HTML-encoded, formatted with the invariant culture. Null writes nothing. A
    /// <see cref="Slot"/> or <see cref="AttributeBag"/> is written as the HTML the engine built.
    /// </summary>
    public void Write<T>(T value)
    {
        switch (value)
        {
            case null:
                return;
            case HtmlContent html:
                html.WriteTo(this);
                return;
            case string text:
                Write(text);
                return;
            case bool flag:
                Write(flag);
                return;
            case IUtf8SpanFormattable formattable:
                Span<byte> buffer = stackalloc byte[FormatBufferSize];
                if (formattable.TryFormat(buffer, out var written, default, CultureInfo.InvariantCulture))
                {
                    WriteEncodedUtf8(buffer[..written]);
                    return;
                }
                break;
        }
        Write(Format(value));
    }

    /// <summary>
    /// <c>{{ Attributes }}</c> between a tag's attributes (<c>&lt;div {{ Attributes }}&gt;</c>): writes the bag, whose
    /// names are validated and whose values are encoded and quoted. Null writes nothing.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributes(AttributeBag? attributes)
    {
        ThrowIfInAttributeValue("{{ Attributes }}");
        attributes?.WriteTo(this);
    }

    internal void ThrowIfInAttributeValue(string what)
    {
        if (_attributeDepth > 0)
        {
            throw new InvalidOperationException(
                $"{what} writes attributes, but this content is being written inside an attribute value (through @yield, @include, @parent or a slot placed in a quoted attribute).");
        }
    }

    /// <summary>Gives a build error: between attributes, encoding alone cannot stop a value from adding attributes.</summary>
    [Obsolete("Between a tag's attributes {{ }} only accepts an AttributeBag, because spaces and '=' in other values would add attributes. Write the value inside a quoted attribute: name=\"{{ value }}\".", error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteAttributes<T>(T value) => throw new NotSupportedException();

    /// <summary>Writes a string without encoding. Only <c>{!! !!}</c> compiles to this.</summary>
    public void WriteRaw(string? value)
    {
        if (value is not null)
            WriteUtf8(value);
    }

    /// <summary>Writes a value without encoding. Only <c>{!! !!}</c> compiles to this.</summary>
    public void WriteRaw<T>(T value)
    {
        if (value is HtmlContent html)
            html.WriteTo(this);
        else
            WriteRaw(Format(value));
    }

    /// <summary>
    /// Formats a value as text with the invariant culture: the text <c>{{ }}</c> would encode. Used for component
    /// attribute values that interpolate <c>{{ }}</c>.
    /// </summary>
    public static string? Format<T>(T value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    /// <summary><c>@class</c>: writes <c>class="..."</c> with every included class, in order.</summary>
    public void WriteClassAttribute(params ReadOnlySpan<ClassEntry> classes)
    {
        ThrowIfInAttributeValue("@class");
        Target.WriteBytes("class=\""u8);
        var first = true;
        foreach (var entry in classes)
        {
            if (!entry.Include || string.IsNullOrEmpty(entry.Name))
                continue;
            if (!first)
                Target.WriteBytes(" "u8);
            Write(entry.Name);
            first = false;
        }
        Target.WriteBytes("\""u8);
    }

    /// <summary><c>@style</c>: writes <c>style="a; b;"</c> with every included declaration, in order.</summary>
    public void WriteStyleAttribute(params ReadOnlySpan<ClassEntry> declarations)
    {
        ThrowIfInAttributeValue("@style");
        Target.WriteBytes("style=\""u8);
        var first = true;
        foreach (var entry in declarations)
        {
            if (!entry.Include || string.IsNullOrEmpty(entry.Name))
                continue;
            if (!first)
                Target.WriteBytes(" "u8);
            var declaration = entry.Name.AsSpan().TrimEnd().TrimEnd(';');
            Write(declaration.ToString());
            Target.WriteBytes(";"u8);
            first = false;
        }
        Target.WriteBytes("\""u8);
    }

    /// <summary><c>@checked</c>, <c>@selected</c>, <c>@disabled</c>, <c>@readonly</c>, <c>@required</c>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteBooleanAttribute(ReadOnlySpan<byte> name, bool condition)
    {
        if (condition)
            WriteLiteral(name);
    }

    // @json outside an attribute (in a <script> element or in text): the JSON as it is. JavaScriptEncoder.Default
    // escapes <, >, &, ' and " inside strings, so the output cannot close a script element or start a tag. The quotes
    // that delimit JSON strings stay literal, so inside an attribute value the generator calls WriteJsonAttribute.

    /// <summary><c>@json</c> in a script element or text: a JSON string.</summary>
    public void WriteJson(string? value)
    {
        if (_attributeDepth > 0)
            WriteJsonAttribute(value);
        else
            WriteJsonCore(value, static (w, v) => w.WriteStringValue(v));
    }

    /// <summary><c>@json</c> in a script element or text: a JSON boolean.</summary>
    public void WriteJson(bool value) => Target.WriteBytes(value ? "true"u8 : "false"u8);

    /// <summary><c>@json</c> in a script element or text: a JSON number.</summary>
    public void WriteJson(int value) => WriteFormatted(value);

    /// <summary><c>@json</c> in a script element or text: a JSON number.</summary>
    public void WriteJson(long value) => WriteFormatted(value);

    /// <summary><c>@json</c> in a script element or text: a JSON number.</summary>
    public void WriteJson(double value) => WriteJsonCore(value, static (w, v) => w.WriteNumberValue(v));

    // Booleans and numbers contain no character that needs encoding, so they are the same in attribute-value mode.

    /// <summary><c>@json</c> in a script element or text: a JSON number.</summary>
    public void WriteJson(decimal value) => WriteJsonCore(value, static (w, v) => w.WriteNumberValue(v));

    /// <summary>
    /// <c>@json(value, AppJsonContext.Default.Type)</c> in a script element or text: serializes with
    /// source-generated metadata, so it stays trim- and AOT-safe. <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, quotes
    /// and non-ASCII inside strings are written as <c>\uXXXX</c> escapes, so the output cannot close a script element.
    /// </summary>
    public void WriteJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (_attributeDepth > 0)
        {
            WriteJsonAttribute(value, typeInfo);
            return;
        }
        using var json = new Utf8JsonWriter(Target, ScriptSafeJson);
        JsonSerializer.Serialize(json, value, typeInfo);
    }

    /// <summary>Gives a build error that says how to serialize other types without reflection.</summary>
    [Obsolete(JsonNeedsMetadata, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteJson<T>(T value) => throw new NotSupportedException();

    // @json inside a quoted attribute value (x-data="{ user: @json(...) }"): the same JSON, HTML-encoded, so its
    // quotes are written as &quot; and cannot end the attribute. The browser decodes the value before Alpine, Vue or
    // a script reads it, so they see the plain JSON.

    /// <summary><c>@json</c> in an attribute value: a JSON string, HTML-encoded.</summary>
    public void WriteJsonAttribute(string? value) => WriteJsonEncoded(value, static (w, v) => w.WriteStringValue(v));

    /// <summary><c>@json</c> in an attribute value: a JSON boolean.</summary>
    public void WriteJsonAttribute(bool value) => WriteJson(value);

    /// <summary><c>@json</c> in an attribute value: a JSON number.</summary>
    public void WriteJsonAttribute(int value) => WriteJson(value);

    /// <summary><c>@json</c> in an attribute value: a JSON number.</summary>
    public void WriteJsonAttribute(long value) => WriteJson(value);

    /// <summary><c>@json</c> in an attribute value: a JSON number.</summary>
    public void WriteJsonAttribute(double value) => WriteJson(value);

    /// <summary><c>@json</c> in an attribute value: a JSON number.</summary>
    public void WriteJsonAttribute(decimal value) => WriteJson(value);

    /// <summary><c>@json(value, AppJsonContext.Default.Type)</c> in an attribute value: the JSON, HTML-encoded.</summary>
    public void WriteJsonAttribute<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        WriteJsonEncoded((value, typeInfo), static (w, v) => JsonSerializer.Serialize(w, v.value, v.typeInfo));
    }

    /// <summary>Gives a build error that says how to serialize other types without reflection.</summary>
    [Obsolete(JsonNeedsMetadata, error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void WriteJsonAttribute<T>(T value) => throw new NotSupportedException();

    private const string JsonNeedsMetadata = "@json needs source-generated metadata for this type: write @json(value, AppJsonContext.Default.TypeName). Strings, booleans and numbers need none.";

    private void WriteJsonCore<T>(T value, Action<Utf8JsonWriter, T> write)
    {
        using var json = new Utf8JsonWriter(Target, ScriptSafeJson);
        write(json, value);
    }

    private void WriteJsonEncoded<T>(T value, Action<Utf8JsonWriter, T> write)
    {
        using var buffer = new PooledBufferWriter(256);
        using (var json = new Utf8JsonWriter(buffer, ScriptSafeJson))
            write(json, value);
        WriteEncodedUtf8(buffer.WrittenSpan);
    }

    private void WriteFormatted<T>(T value) where T : IUtf8SpanFormattable
    {
        var span = Target.GetSpan(32);
        if (value.TryFormat(span, out var written, default, CultureInfo.InvariantCulture))
        {
            Target.Advance(written);
            return;
        }
        Write(value.ToString());
    }

    private void WriteEncodedUtf8(ReadOnlySpan<byte> utf8)
    {
        while (!utf8.IsEmpty)
        {
            var special = utf8.IndexOfAny(HtmlSpecialBytes);
            if (special < 0)
            {
                Target.WriteBytes(utf8);
                return;
            }
            Target.WriteBytes(utf8[..special]);
            WriteEntity((char)utf8[special]);
            utf8 = utf8[(special + 1)..];
        }
    }

    /// <summary>The text HTML-encoded as <see cref="Write(string)"/> writes it.</summary>
    internal static string Encode(string value)
    {
        var special = value.AsSpan().IndexOfAny(HtmlSpecialChars);
        if (special < 0)
            return value;
        var builder = new System.Text.StringBuilder(value.Length + 16).Append(value, 0, special);
        foreach (var c in value.AsSpan(special))
        {
            builder.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#039;",
                _ => null,
            } ?? c.ToString());
        }
        return builder.ToString();
    }

    private void WriteEntity(char c) => Target.WriteBytes(c switch
    {
        '&' => "&amp;"u8,
        '<' => "&lt;"u8,
        '>' => "&gt;"u8,
        '"' => "&quot;"u8,
        _ => "&#039;"u8,
    });

    private void WriteUtf8(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            var take = Math.Min(text.Length, ChunkChars);
            // Never split a surrogate pair across chunks.
            if (take < text.Length && char.IsHighSurrogate(text[take - 1]))
                take--;
            var chunk = text[..take];
            var span = Target.GetSpan(Encoding.UTF8.GetMaxByteCount(chunk.Length));
            Target.Advance(Encoding.UTF8.GetBytes(chunk, span));
            text = text[take..];
        }
    }
}
