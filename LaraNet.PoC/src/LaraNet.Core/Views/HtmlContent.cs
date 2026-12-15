using System.ComponentModel;

namespace LaraNet.Core.Views;

/// <summary>
/// HTML the template engine built itself, written by <c>{{ }}</c> without encoding. Only this assembly can derive
/// from it, so application code cannot turn a string into trusted HTML: <c>{!! !!}</c> stays the only raw path.
/// </summary>
public abstract class HtmlContent
{
    private protected HtmlContent()
    {
    }

    internal abstract void WriteTo(HtmlWriter writer);
}

/// <summary>
/// The content a caller passes to a component: the default slot (<c>{{ Slot }}</c>) or a named slot declared as a
/// <c>Slot</c> prop and filled with <c>&lt;x-slot:name&gt;</c>. A slot renders lazily, straight into the output,
/// each time the component writes it.
/// </summary>
public sealed class Slot : HtmlContent
{
    /// <summary>A slot with no content.</summary>
    public static readonly Slot Empty = new(static () => { }, isEmpty: true, AttributeBag.Empty);

    private readonly Action _render;

    /// <summary>Called by generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Slot(Action render, bool isEmpty, AttributeBag attributes)
    {
        _render = render ?? throw new ArgumentNullException(nameof(render));
        IsEmpty = isEmpty;
        Attributes = attributes ?? AttributeBag.Empty;
    }

    /// <summary>True when the caller passed nothing but whitespace. Known at build time.</summary>
    public bool IsEmpty { get; }

    /// <summary>True when the caller passed some content.</summary>
    public bool HasContent => !IsEmpty;

    /// <summary>Attributes written on <c>&lt;x-slot:name class="..."&gt;</c>.</summary>
    public AttributeBag Attributes { get; }

    internal override void WriteTo(HtmlWriter writer) => _render();
}

/// <summary>
/// The attributes passed to a component that are not props, like Blade's <c>$attributes</c>. Writing the bag
/// with <c>{{ Attributes }}</c> encodes every value. Methods return new bags; a bag is never changed.
/// </summary>
/// <remarks>
/// Attribute names are checked when a bag is built: a name that is empty or contains whitespace, a control
/// character, <c>" ' &lt; &gt; / =</c> throws <see cref="ArgumentException"/>, so a name that comes from data can
/// never add other attributes. Values are always encoded and quoted.
/// </remarks>
public sealed class AttributeBag : HtmlContent
{
    /// <summary>A bag with no attributes.</summary>
    public static readonly AttributeBag Empty = new(Array.Empty<(string, AttributeValue)>());

    private readonly (string Name, AttributeValue Value)[] _items;

    /// <summary>Creates a bag. Later attributes with the same name replace earlier ones.</summary>
    /// <exception cref="ArgumentException">A name is not a valid HTML attribute name.</exception>
    public AttributeBag(params ReadOnlySpan<(string Name, AttributeValue Value)> attributes)
    {
        var items = new (string Name, AttributeValue Value)[attributes.Length];
        var count = 0;
        foreach (var (name, value) in attributes)
        {
            ValidateName(name);
            var index = IndexOf(items, count, name);
            if (index >= 0)
                items[index] = (name, value);
            else
                items[count++] = (name, value);
        }
        _items = count == items.Length ? items : items[..count];
    }

    private AttributeBag((string Name, AttributeValue Value)[] items) => _items = items;

    /// <summary>True when the bag has no attributes.</summary>
    public bool IsEmpty => _items.Length == 0;

    /// <summary>True when the bag has an attribute with this name (case-insensitive).</summary>
    public bool Has(string name) => IndexOf(_items, _items.Length, name) >= 0;

    /// <summary>The attribute's text, <c>"true"</c> for a valueless attribute, or null when absent or false.</summary>
    public string? Get(string name)
    {
        var index = IndexOf(_items, _items.Length, name);
        return index < 0 ? null : _items[index].Value.Text;
    }

    /// <summary>
    /// Blade's <c>$attributes-&gt;merge([...])</c>: the defaults, with the passed attributes on top. <c>class</c> and
    /// <c>style</c> are appended to the default; every other passed attribute replaces the default.
    /// </summary>
    /// <exception cref="ArgumentException">A default's name is not a valid HTML attribute name.</exception>
    public AttributeBag Merge(params ReadOnlySpan<(string Name, AttributeValue Value)> defaults)
    {
        var result = new (string Name, AttributeValue Value)[defaults.Length + _items.Length];
        var count = 0;
        foreach (var (name, value) in defaults)
        {
            ValidateName(name);
            var index = IndexOf(result, count, name);
            if (index >= 0)
                result[index] = (name, value);
            else
                result[count++] = (name, value);
        }
        foreach (var item in _items)
        {
            var index = IndexOf(result, count, item.Name);
            if (index < 0)
            {
                result[count++] = item;
                continue;
            }
            var appendable = string.Equals(item.Name, "class", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Name, "style", StringComparison.OrdinalIgnoreCase);
            var existing = result[index].Value.Text;
            result[index] = appendable && !string.IsNullOrEmpty(existing) && item.Value.Text is { } added
                ? (result[index].Name, Join(item.Name, existing, added))
                : item;
        }
        return new AttributeBag(count == result.Length ? result : result[..count]);
    }

    /// <summary>Blade's <c>$attributes-&gt;class([...])</c>: merges the included classes into <c>class</c>.</summary>
    public AttributeBag Class(params ReadOnlySpan<ClassEntry> classes)
    {
        var names = new List<string>(classes.Length);
        foreach (var entry in classes)
        {
            if (entry.Include && !string.IsNullOrEmpty(entry.Name))
                names.Add(entry.Name);
        }
        return Merge(("class", string.Join(' ', names)));
    }

    /// <summary>Only the named attributes.</summary>
    public AttributeBag Only(params ReadOnlySpan<string> names) => Filter(names, keep: true);

    /// <summary>Every attribute except the named ones.</summary>
    public AttributeBag Except(params ReadOnlySpan<string> names) => Filter(names, keep: false);

    internal override void WriteTo(HtmlWriter writer)
    {
        writer.ThrowIfInAttributeValue("An AttributeBag");
        var first = true;
        foreach (var (name, value) in _items)
        {
            if (value.IsOmitted)
                continue;
            if (!first)
                writer.WriteLiteral(" "u8);
            first = false;
            writer.Write(name);
            if (value.IsFlag)
                continue;
            writer.WriteLiteral("=\""u8);
            writer.Write(value.Text);
            writer.WriteLiteral("\""u8);
        }
    }

    /// <summary>
    /// Throws unless <paramref name="name"/> is a valid HTML attribute name: not empty, and without whitespace,
    /// control characters, noncharacters or any of <c>" ' &lt; &gt; / =</c>.
    /// </summary>
    internal static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        foreach (var c in name)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '<' or '>' or '/' or '=' or '\uFFFE' or '\uFFFF'
                || (c >= '\uFDD0' && c <= '\uFDEF'))
            {
                throw new ArgumentException(
                    $"'{name}' is not a valid HTML attribute name: names cannot contain whitespace, control characters or \" ' < > / =.",
                    nameof(name));
            }
        }
    }

    private AttributeBag Filter(ReadOnlySpan<string> names, bool keep)
    {
        var result = new (string Name, AttributeValue Value)[_items.Length];
        var count = 0;
        foreach (var item in _items)
        {
            if (Contains(names, item.Name) == keep)
                result[count++] = item;
        }
        return count == 0 ? Empty : new AttributeBag(count == result.Length ? result : result[..count]);
    }

    private static int IndexOf((string Name, AttributeValue Value)[] items, int count, string name)
    {
        for (var i = 0; i < count; i++)
        {
            if (string.Equals(items[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static bool Contains(ReadOnlySpan<string> names, string name)
    {
        foreach (var candidate in names)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string Join(string name, string existing, string added)
        => string.Equals(name, "style", StringComparison.OrdinalIgnoreCase)
            ? existing.TrimEnd().TrimEnd(';') + "; " + added
            : existing + " " + added;
}

/// <summary>
/// One attribute value in an <see cref="AttributeBag"/>: text, or a flag. <c>true</c> writes the bare attribute
/// name (<c>required</c>); <c>false</c> and null omit the attribute.
/// </summary>
public readonly struct AttributeValue
{
    private readonly string? _text;
    private readonly bool _flag;

    private AttributeValue(string? text, bool flag)
    {
        _text = text;
        _flag = flag;
    }

    /// <summary>The value as text: the string, <c>"true"</c> for a true flag, or null.</summary>
    public string? Text => _flag ? "true" : _text;

    internal bool IsFlag => _flag;

    internal bool IsOmitted => !_flag && _text is null;

    /// <summary>A text value; null omits the attribute.</summary>
    public static implicit operator AttributeValue(string? text) => new(text, flag: false);

    /// <summary>A flag: true writes the bare name, false omits the attribute.</summary>
    public static implicit operator AttributeValue(bool flag) => new(null, flag);

    /// <summary>Converts a bound component attribute (<c>:name="expression"</c>) that is not a prop.</summary>
    public static AttributeValue From<T>(T value) => value switch
    {
        null => default,
        bool flag => flag,
        AttributeValue attribute => attribute,
        _ => HtmlWriter.Format(value),
    };
}

/// <summary>
/// One entry of <c>@class</c>, <c>@style</c> or <see cref="AttributeBag.Class"/>: a name that is always included
/// (<c>"p-4"</c>), or a name with a condition (<c>("font-bold", Model.IsActive)</c>).
/// </summary>
public readonly record struct ClassEntry(string Name, bool Include)
{
    /// <summary>A name that is always included.</summary>
    public static implicit operator ClassEntry(string name) => new(name, true);

    /// <summary>A name included when the condition is true.</summary>
    public static implicit operator ClassEntry((string Name, bool Include) entry) => new(entry.Name, entry.Include);
}

/// <summary>
/// The result of <c>__html("key", ...)</c>: a translation line whose own markup is trusted (it comes from the
/// application's <c>lang/</c> files) with every replacement value HTML-encoded. <c>{{ }}</c> writes it as HTML; in a
/// quoted attribute value the whole text is encoded, markup included.
/// </summary>
public sealed class TranslatedHtml : HtmlContent
{
    internal TranslatedHtml(string html, string text)
    {
        Html = html;
        Text = text;
    }

    /// <summary>The HTML: the line's markup as written, the replacement values encoded.</summary>
    public string Html { get; }

    /// <summary>The plain translation, as <c>__()</c> gives it.</summary>
    public string Text { get; }

    internal override void WriteTo(HtmlWriter writer)
    {
        if (writer.InAttributeValue)
            writer.Write(Text);
        else
            writer.WriteRaw(Html);
    }

    /// <inheritdoc/>
    public override string ToString() => Html;
}
