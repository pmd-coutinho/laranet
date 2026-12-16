// Ported from libxml2 (HTMLparser.c, HTMLtree.c, SAX2.c), MIT License,
// Copyright (C) 1998-2012 Daniel Veillard. All Rights Reserved. Copyright (C) The Libxml2 Contributors.
// See THIRD-PARTY-NOTICES.md.
using System.Globalization;
using System.Text;

namespace LaraNet.Mail.Rendering;

/// <summary>libxml2's data modes (include/private/html.h): how an element's content is tokenized.</summary>
internal enum HtmlDataMode
{
    None = 0,
    Rcdata = 1,
    RawText = 2,
    PlainText = 3,
    Script = 4,
    ScriptEsc1 = 5,
    ScriptEsc2 = 6,
}

/// <summary>One row of libxml2's <c>html40ElementTable</c>: the fields the parser and the serializer read.</summary>
internal readonly record struct HtmlElementInfo(int EndTag, bool Empty, int Inline, HtmlDataMode DataMode)
{
    public bool IsInline => Inline != 0;
}

internal enum LxKind
{
    Document,
    Element,
    Text,
    /// <summary>Raw text (<c>style</c>, <c>script</c>): libxml2's <c>HTML_PRESERVE_NODE</c>, written without escaping.</summary>
    Preserve,
    Comment,
}

/// <summary>An attribute; a null value is an attribute with no text child, written without <c>="..."</c>.</summary>
internal sealed class LxAttribute(string name, string? value)
{
    public string Name { get; } = name;

    public string? Value { get; set; } = value;
}

/// <summary>A node of the tree libxml2's HTML parser builds (a DOMDocument in PHP).</summary>
internal sealed class LxNode(LxKind kind, string name = "")
{
    public LxKind Kind { get; } = kind;

    public string Name { get; } = name;

    public StringBuilder? Content { get; set; }

    public LxNode? Parent { get; set; }

    public List<LxNode> Children { get; } = [];

    public List<LxAttribute> Attributes { get; } = [];

    /// <summary>The document's DOCTYPE (<c>intSubset</c>): name, public id, system id.</summary>
    public (string? Name, string? PublicId, string? SystemId)? Doctype { get; set; }

    public LxNode? Next => Parent is null ? null : NextOf(this);

    public LxNode? Last => Children.Count == 0 ? null : Children[^1];

    public string? GetAttribute(string name)
    {
        foreach (var attribute in Attributes)
            if (string.Equals(attribute.Name, name, StringComparison.Ordinal))
                return attribute.Value;
        return null;
    }

    /// <summary>DOMElement::setAttribute: replaces the value in place, or appends the attribute.</summary>
    public void SetAttribute(string name, string value)
    {
        foreach (var attribute in Attributes)
        {
            if (string.Equals(attribute.Name, name, StringComparison.Ordinal))
            {
                attribute.Value = value;
                return;
            }
        }
        Attributes.Add(new LxAttribute(name, value));
    }

    public void Append(LxNode child)
    {
        child.Parent = this;
        Children.Add(child);
    }

    public IEnumerable<LxNode> Elements()
    {
        foreach (var child in Children)
        {
            if (child.Kind == LxKind.Element)
                yield return child;
        }
    }

    /// <summary>Every element below this node, in document order.</summary>
    public IEnumerable<LxNode> Descendants()
    {
        var stack = new Stack<(LxNode Node, int Index)>();
        stack.Push((this, 0));
        while (stack.Count > 0)
        {
            var (node, index) = stack.Pop();
            if (index >= node.Children.Count)
                continue;
            stack.Push((node, index + 1));
            var child = node.Children[index];
            if (child.Kind != LxKind.Element)
                continue;
            yield return child;
            stack.Push((child, 0));
        }
    }

    private static LxNode? NextOf(LxNode node)
    {
        var siblings = node.Parent!.Children;
        var index = siblings.IndexOf(node);
        return index >= 0 && index + 1 < siblings.Count ? siblings[index + 1] : null;
    }
}

/// <summary>
/// A port of the parts of libxml2 2.15's HTML parser (HTMLparser.c, with SAX2.c building the tree) that PHP's
/// <c>DOMDocument::loadHTML</c> runs with its default options: the HTML5 tokenizer, the HTML 4 implied elements and
/// end tags, and whitespace kept as text. <c>CssToInlineStyles</c> (Laravel's Markdown mail) parses the mail with it,
/// so the tree, and the HTML written back from it, must be the same.
/// </summary>
internal sealed class LibxmlHtmlParser
{
    private const int InsertInHead = 3;
    private const int InsertInBody = 10;

    private readonly string _s;
    private int _pos;
    private readonly LxNode _doc = new(LxKind.Document);
    private readonly List<string> _names = [];
    private readonly List<LxNode> _nodes = [];
    private int _html;
    private int _depth;
    private HtmlDataMode _endCheckState;

    private LibxmlHtmlParser(string input) => _s = input;

    /// <summary>
    /// Parses <paramref name="html"/> as <c>CssToInlineStyles::createDomDocumentFromHtml</c> does: characters above
    /// U+007F are first written as numeric references (<c>mb_encode_numericentity</c>), then parsed.
    /// </summary>
    public static LxNode Parse(string html)
    {
        var parser = new LibxmlHtmlParser(EncodeNumericEntities(html));
        parser.ParseDocument();
        return parser._doc;
    }

    /// <summary>PHP's <c>mb_encode_numericentity($html, [0x80, 0x10FFFF, 0, 0x1FFFFF], 'UTF-8')</c>.</summary>
    internal static string EncodeNumericEntities(string html)
    {
        var i = 0;
        while (i < html.Length && html[i] < 0x80)
            i++;
        if (i == html.Length)
            return html;
        var builder = new StringBuilder(html.Length + 64);
        builder.Append(html, 0, i);
        for (; i < html.Length; i++)
        {
            var c = html[i];
            if (c < 0x80)
            {
                builder.Append(c);
                continue;
            }
            int code = c;
            if (char.IsHighSurrogate(c) && i + 1 < html.Length && char.IsLowSurrogate(html[i + 1]))
            {
                code = char.ConvertToUtf32(c, html[i + 1]);
                i++;
            }
            builder.Append("&#").Append(code.ToString(CultureInfo.InvariantCulture)).Append(';');
        }
        return builder.ToString();
    }

    private char Cur => _pos < _s.Length ? _s[_pos] : '\0';

    private char Nxt(int n) => _pos + n < _s.Length ? _s[_pos + n] : '\0';

    private char Upp(int n) => char.ToUpperInvariant(Nxt(n));

    private string? Name => _names.Count == 0 ? null : _names[^1];

    private LxNode? Node => _nodes.Count == 0 ? null : _nodes[^1];

    private static bool IsWs(char c) => c == ' ' || (c >= '\t' && c <= '\r' && c != '\v');

    private static bool IsAsciiLetter(char c) => (c | 0x20) >= 'a' && (c | 0x20) <= 'z';

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    private static bool IsHex(char c) => IsDigit(c) || ((c | 0x20) >= 'a' && (c | 0x20) <= 'f');

    private static bool IsAlnum(char c) => IsAsciiLetter(c) || IsDigit(c);

    public static HtmlElementInfo? Lookup(string name)
        => LibxmlTables.Elements.TryGetValue(name.ToLowerInvariant(), out var info) ? info : null;

    private void SkipBlanks()
    {
        while (_pos < _s.Length && IsWs(_s[_pos]))
            _pos++;
    }

    // ------------------------------------------------------------------------------------------- SAX2 tree

    private void NamePush(string name)
    {
        if (_html < InsertInHead && name == "head")
            _html = InsertInHead;
        if (_html < InsertInBody && name == "body")
            _html = InsertInBody;
        _names.Add(name);
    }

    private void NamePop()
    {
        if (_names.Count > 0)
            _names.RemoveAt(_names.Count - 1);
    }

    private void StartElement(string name, List<LxAttribute>? attributes)
    {
        var element = new LxNode(LxKind.Element, name);
        (Node ?? _doc).Append(element);
        _nodes.Add(element);
        if (attributes is not null)
            element.Attributes.AddRange(attributes);
    }

    private void EndElement()
    {
        if (_nodes.Count > 0)
            _nodes.RemoveAt(_nodes.Count - 1);
    }

    private void Text(string text, LxKind kind)
    {
        var parent = Node;
        if (parent is null || text.Length == 0)
            return;
        var last = parent.Last;
        if (last is not null && last.Kind == kind)
        {
            last.Content!.Append(text);
            return;
        }
        parent.Append(new LxNode(kind) { Content = new StringBuilder(text) });
    }

    private void Comment(string text)
        => (Node ?? _doc).Append(new LxNode(LxKind.Comment) { Content = new StringBuilder(text) });

    // ------------------------------------------------------------------------------------------- auto close

    private static int EndPriority(string name) => name switch
    {
        "div" => 150,
        "td" or "th" => 160,
        "tr" => 170,
        "thead" or "tbody" or "tfoot" => 180,
        "table" => 190,
        "head" or "body" => 200,
        "html" => 220,
        _ => 100,
    };

    private void PopElement()
    {
        EndElement();
        NamePop();
    }

    private void AutoCloseOnClose(string newTag)
    {
        var priority = EndPriority(newTag);
        int i;
        for (i = _names.Count - 1; i >= 0; i--)
        {
            if (_names[i] == newTag)
                break;
            if (EndPriority(_names[i]) > priority)
                return;
        }
        if (i < 0)
            return;
        while (Name != newTag)
            PopElement();
    }

    private void AutoCloseOnEnd()
    {
        for (var i = _names.Count - 1; i >= 0; i--)
            PopElement();
    }

    private void AutoClose(string newTag)
    {
        while (Name is { } name && LibxmlTables.StartClose.Contains(name + " " + newTag))
            PopElement();
    }

    private void CheckImplied(string newTag)
    {
        if (newTag == "html")
            return;
        if (_names.Count <= 0)
        {
            NamePush("html");
            StartElement("html", null);
        }
        if (newTag is "body" or "head")
            return;
        if (_names.Count <= 1 && newTag is "script" or "style" or "meta" or "link" or "title" or "base")
        {
            if (_html >= InsertInHead)
                return;
            NamePush("head");
            StartElement("head", null);
        }
        else if (newTag is not ("noframes" or "frame" or "frameset"))
        {
            if (_html >= InsertInBody)
                return;
            foreach (var name in _names)
            {
                if (name is "body" or "head")
                    return;
            }
            NamePush("body");
            StartElement("body", null);
        }
    }

    private void StartCharData()
    {
        if (Name == "head")
            AutoClose("p");
        CheckImplied("p");
    }

    // ------------------------------------------------------------------------------------------- document

    private void ParseDocument()
    {
        if (_s.Length > 0 && _s[0] == '﻿')
            _pos = 1;
        SkipBlanks();
        while (Cur == '<')
        {
            if (Nxt(1) == '!')
            {
                if (Nxt(2) == '-' && Nxt(3) == '-')
                {
                    _pos += 4;
                    ParseComment(bogus: false);
                }
                else if (IsDoctype())
                {
                    ParseDoctype();
                }
                else
                {
                    _pos += 2;
                    ParseComment(bogus: true);
                }
            }
            else if (Nxt(1) == '?')
            {
                _pos += 1;
                ParseComment(bogus: true);
            }
            else
            {
                break;
            }
            SkipBlanks();
        }
        ParseContent();
        // xmlSAX2EndDocument: a document without a DOCTYPE gets HTML 4.0 Transitional's.
        _doc.Doctype ??= ("html", "-//W3C//DTD HTML 4.0 Transitional//EN", "http://www.w3.org/TR/REC-html40/loose.dtd");
    }

    private bool IsDoctype()
        => Upp(2) == 'D' && Upp(3) == 'O' && Upp(4) == 'C' && Upp(5) == 'T' && Upp(6) == 'Y' && Upp(7) == 'P' && Upp(8) == 'E';

    private void ParseContent()
    {
        while (_pos < _s.Length)
        {
            var mode = _endCheckState;
            if (mode == HtmlDataMode.None && Cur == '<')
            {
                if (Nxt(1) == '/')
                {
                    ParseEndTag();
                }
                else if (Nxt(1) == '!')
                {
                    if (IsDoctype())
                    {
                        ParseDoctype();
                    }
                    else if (Nxt(2) == '-' && Nxt(3) == '-')
                    {
                        _pos += 4;
                        ParseComment(bogus: false);
                    }
                    else
                    {
                        _pos += 2;
                        ParseComment(bogus: true);
                    }
                }
                else if (Nxt(1) == '?')
                {
                    _pos += 1;
                    ParseComment(bogus: true);
                }
                else if (IsAsciiLetter(Nxt(1)))
                {
                    ParseElementInternal();
                }
                else
                {
                    StartCharData();
                    Text("<", LxKind.Text);
                    _pos += 1;
                }
            }
            else
            {
                ParseCharData();
            }
        }
        AutoCloseOnEnd();
    }

    private void ParseDoctype()
    {
        _pos += 9;
        SkipBlanks();
        string? name = null;
        string? publicId = null;
        string? systemId = null;
        if (_pos < _s.Length && Cur != '>')
        {
            name = ParseData(static c => IsWs(c) || c == '>', comment: false, refs: false);
            SkipBlanks();
        }
        if (Upp(0) == 'P' && Upp(1) == 'U' && Upp(2) == 'B' && Upp(3) == 'L' && Upp(4) == 'I' && Upp(5) == 'C')
        {
            _pos += 6;
            SkipBlanks();
            publicId = ParseDoctypeLiteral();
            if (publicId is not null)
            {
                SkipBlanks();
                systemId = ParseDoctypeLiteral();
            }
        }
        else if (Upp(0) == 'S' && Upp(1) == 'Y' && Upp(2) == 'S' && Upp(3) == 'T' && Upp(4) == 'E' && Upp(5) == 'M')
        {
            _pos += 6;
            SkipBlanks();
            systemId = ParseDoctypeLiteral();
        }
        // htmlSkipBogusDoctype
        while (_pos < _s.Length)
        {
            if (_s[_pos++] == '>')
                break;
        }
        _doc.Doctype ??= (name, publicId, systemId);
    }

    private string? ParseDoctypeLiteral()
    {
        string? value;
        if (Cur == '"')
        {
            _pos++;
            value = ParseData(static c => c is '"' or '>', comment: false, refs: false);
            if (Cur == '"')
                _pos++;
        }
        else if (Cur == '\'')
        {
            _pos++;
            value = ParseData(static c => c is '\'' or '>', comment: false, refs: false);
            if (Cur == '\'')
                _pos++;
        }
        else
        {
            return null;
        }
        return value;
    }

    private void ParseComment(bool bogus)
    {
        string comment = string.Empty;
        if (bogus)
        {
            comment = ParseData(static c => c == '>', comment: false, refs: false);
            if (Cur == '>')
                _pos++;
        }
        else
        {
            if (Cur == '>')
                _pos++;
            else if (Cur == '-' && Nxt(1) == '>')
                _pos += 2;
            else
                comment = ParseData(static c => c == '-', comment: true, refs: false);
        }
        Comment(comment);
    }

    /// <summary>htmlParseData: text up to a character of the mask, with references decoded when <paramref name="refs"/>.</summary>
    private string ParseData(Func<char, bool> mask, bool comment, bool refs)
    {
        var builder = new StringBuilder();
        var termSkip = -1;
        while (_pos < _s.Length)
        {
            var c = _s[_pos];
            if (c < 64 && mask(c))
            {
                if (comment)
                {
                    var avail = _s.Length - _pos;
                    if (avail < 2)
                        termSkip = 1;
                    else if (_s[_pos + 1] == '-')
                    {
                        if (avail < 3)
                            termSkip = 2;
                        else if (_s[_pos + 2] == '>')
                            termSkip = 3;
                        else if (_s[_pos + 2] == '!')
                        {
                            if (avail < 4)
                                termSkip = 3;
                            else if (_s[_pos + 3] == '>')
                                termSkip = 4;
                        }
                    }
                    if (termSkip >= 0)
                        break;
                }
                else
                {
                    termSkip = 0;
                    break;
                }
            }
            switch (c)
            {
                case '&' when refs:
                    if (TryCharRef(builder) || TryNamedRef(builder, isAttr: true))
                        continue;
                    break;
                case '\0':
                    builder.Append('�');
                    _pos++;
                    continue;
                case '\r':
                    _pos++;
                    if (Cur != '\n')
                        builder.Append('\n');
                    continue;
            }
            builder.Append(c);
            _pos++;
        }
        if (termSkip > 0)
            _pos += termSkip;
        return builder.ToString();
    }

    /// <summary>A numeric reference at the cursor (<c>&amp;#39;</c>, <c>&amp;#x27</c>), decoded into <paramref name="output"/>.</summary>
    private bool TryCharRef(StringBuilder output)
    {
        if (Nxt(1) != '#')
            return false;
        int radix;
        int start;
        if ((Nxt(2) | 0x20) == 'x' && IsHex(Nxt(3)))
        {
            radix = 16;
            start = _pos + 3;
        }
        else if (IsDigit(Nxt(2)))
        {
            radix = 10;
            start = _pos + 2;
        }
        else
        {
            return false;
        }
        var i = start;
        var cp = 0;
        while (i < _s.Length)
        {
            var c = _s[i];
            int digit;
            if (IsDigit(c))
                digit = c - '0';
            else if (radix == 16 && (c | 0x20) >= 'a' && (c | 0x20) <= 'f')
                digit = (c | 0x20) - 'a' + 10;
            else
                break;
            cp = cp * radix + digit;
            if (cp >= 0x110000)
                cp = 0x110000;
            i++;
        }
        if (i < _s.Length && _s[i] == ';')
            i++;
        _pos = i;
        AppendCodePoint(output, cp);
        return true;
    }

    private static readonly int[] C1Remap =
    [
        0x20AC, 0x0081, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021,
        0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0x008D, 0x017D, 0x008F,
        0x0090, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014,
        0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0x009D, 0x017E, 0x0178,
    ];

    private static void AppendCodePoint(StringBuilder output, int c)
    {
        if (c >= 0x80 && c < 0xA0)
            c = C1Remap[c - 0x80];
        else if (c <= 0 || (c >= 0xD800 && c < 0xE000) || c > 0x10FFFF)
            c = 0xFFFD;
        output.Append(char.ConvertFromUtf32(c));
    }

    /// <summary>
    /// htmlFindEntityPrefix: the longest HTML5 named reference at the cursor that ends with a semicolon, or that may
    /// end without one (in an attribute, only when no letter, digit or <c>=</c> follows).
    /// </summary>
    private bool TryNamedRef(StringBuilder output, bool isAttr)
    {
        var start = _pos + 1;
        if (start >= _s.Length || !IsAsciiLetter(_s[start]))
            return false;
        var end = start;
        while (end < _s.Length && end - start < 40 && IsAlnum(_s[end]))
            end++;
        string? match = null;
        var matchEnd = 0;
        for (var length = 1; start + length <= end; length++)
        {
            if (!HtmlEntityTable.Entities.TryGetValue(_s.Substring(start, length), out var entity))
                continue;
            var termIndex = start + length;
            var term = termIndex < _s.Length ? _s[termIndex] : '\0';
            var isTerm = term == ';' || (entity.Legacy && (!isAttr || (!IsAlnum(term) && term != '=')));
            if (!isTerm)
                continue;
            match = entity.Value;
            matchEnd = term == ';' ? termIndex + 1 : termIndex;
        }
        if (match is null)
            return false;
        output.Append(match);
        _pos = matchEnd;
        return true;
    }

    // ------------------------------------------------------------------------------------------- elements

    private string ParseHtmlName(bool attr)
    {
        var stop = attr ? '=' : ' ';
        var builder = new StringBuilder();
        while (_pos < _s.Length)
        {
            var c = _s[_pos];
            if (builder.Length != 0 && (c == '/' || c == '>' || c == stop || IsWs(c)))
                break;
            if (c == '\0')
                builder.Append('�');
            else
                builder.Append(c >= 'A' && c <= 'Z' ? (char)(c + 0x20) : c);
            _pos++;
        }
        return builder.ToString();
    }

    private string? ParseAttValue()
    {
        string value;
        if (Cur == '"')
        {
            _pos++;
            value = ParseData(static c => c == '"', comment: false, refs: true);
            if (Cur == '"')
                _pos++;
        }
        else if (Cur == '\'')
        {
            _pos++;
            value = ParseData(static c => c == '\'', comment: false, refs: true);
            if (Cur == '\'')
                _pos++;
        }
        else
        {
            value = ParseData(static c => c is '\t' or '\n' or '\f' or '\r' or ' ' or '>', comment: false, refs: true);
        }
        return value;
    }

    private void ParseStartTag()
    {
        _endCheckState = HtmlDataMode.None;
        _pos++;
        var name = ParseHtmlName(attr: false);
        if (name.Length == 0)
            return;
        var discard = false;
        AutoClose(name);
        CheckImplied(name);
        if (_names.Count > 0 && name == "html")
        {
            discard = true;
            _depth++;
        }
        if (_names.Count != 1 && name == "head")
        {
            discard = true;
            _depth++;
        }
        if (name == "body")
        {
            foreach (var open in _names)
            {
                if (open == "body")
                {
                    discard = true;
                    _depth++;
                }
            }
        }

        SkipBlanks();
        var attributes = new List<LxAttribute>();
        while (_pos < _s.Length && Cur != '>' && (Cur != '/' || Nxt(1) != '>'))
        {
            if (Cur == '/')
            {
                _pos++;
                SkipBlanks();
                continue;
            }
            var attributeName = ParseHtmlName(attr: true);
            string? value = null;
            SkipBlanks();
            if (Cur == '=')
            {
                _pos++;
                SkipBlanks();
                value = ParseAttValue();
            }
            if (attributeName.Length > 0 && attributes.All(a => a.Name != attributeName))
            {
                if (value is null && LibxmlHtmlWriter.IsBooleanAttribute(attributeName))
                    value = attributeName;
                attributes.Add(new LxAttribute(attributeName, value));
            }
            SkipBlanks();
        }
        if (_pos >= _s.Length)
            return;
        if (!discard)
        {
            NamePush(name);
            StartElement(name, attributes);
        }
    }

    private void ParseElementInternal()
    {
        ParseStartTag();
        var name = Name;
        if (name is null)
            return;
        if (Cur == '/' && Nxt(1) == '>')
        {
            _pos += 2;
            PopElement();
            return;
        }
        if (Cur != '>')
            return;
        _pos++;
        var info = Lookup(name);
        if (info is { Empty: true })
        {
            PopElement();
            return;
        }
        if (info is { } i)
            _endCheckState = i.DataMode;
    }

    private void ParseEndTag()
    {
        _endCheckState = HtmlDataMode.None;
        _pos += 2;
        if (_pos >= _s.Length)
        {
            StartCharData();
            Text("</", LxKind.Text);
            return;
        }
        if (Cur == '>')
        {
            _pos++;
            return;
        }
        if (!IsAsciiLetter(Cur))
        {
            ParseComment(bogus: true);
            return;
        }
        var name = ParseHtmlName(attr: false);
        SkipBlanks();
        while (_pos < _s.Length && Cur != '>' && (Cur != '/' || Nxt(1) != '>'))
        {
            if (Cur == '/')
            {
                _pos++;
                SkipBlanks();
                continue;
            }
            ParseHtmlName(attr: true);
            SkipBlanks();
            if (Cur == '=')
            {
                _pos++;
                SkipBlanks();
                ParseAttValue();
            }
            SkipBlanks();
        }
        if (Cur == '>')
            _pos++;
        else if (Cur == '/' && Nxt(1) == '>')
            _pos += 2;
        else
            return;

        if (_depth > 0 && name is "html" or "body" or "head")
        {
            _depth--;
            return;
        }
        if (!_names.Contains(name))
            return;
        AutoCloseOnClose(name);
        if (Name == name)
            PopElement();
    }

    // ------------------------------------------------------------------------------------------- character data

    /// <summary>htmlParseCharData: text up to the next tag (or, in a raw-text element, up to its end tag).</summary>
    private void ParseCharData()
    {
        var mode = _endCheckState;
        var complete = false;
        var chunk = new StringBuilder();
        while (_pos < _s.Length)
        {
            var c = _s[_pos];
            string? replacement = null;
            var flush = false;
            switch (c)
            {
                case '<':
                    if (mode == HtmlDataMode.None)
                    {
                        complete = true;
                        break;
                    }
                    if (mode == HtmlDataMode.PlainText)
                        goto default;
                    if (TryRawTextEnd(ref mode))
                    {
                        complete = true;
                        break;
                    }
                    goto default;
                case '-' when mode is HtmlDataMode.ScriptEsc1 or HtmlDataMode.ScriptEsc2:
                    if (Nxt(1) == '-' && Nxt(2) == '>')
                        mode = HtmlDataMode.Script;
                    goto default;
                case '&' when mode is HtmlDataMode.None or HtmlDataMode.Rcdata:
                    {
                        var decoded = new StringBuilder();
                        if (TryCharRef(decoded) || TryNamedRef(decoded, isAttr: false))
                        {
                            replacement = decoded.ToString();
                            flush = true;
                            break;
                        }
                        goto default;
                    }
                case '\0':
                    _pos++;
                    replacement = mode == HtmlDataMode.None ? string.Empty : "�";
                    flush = true;
                    break;
                case '\r':
                    _pos++;
                    replacement = Cur == '\n' ? string.Empty : "\n";
                    flush = true;
                    break;
                default:
                    chunk.Append(c);
                    _pos++;
                    continue;
            }
            if (complete)
                break;
            if (flush)
            {
                if (chunk.Length > 0)
                {
                    CharDataCallback(chunk.ToString(), mode);
                    chunk.Clear();
                }
                if (!string.IsNullOrEmpty(replacement))
                    CharDataCallback(replacement, mode);
            }
        }
        if (chunk.Length > 0)
            CharDataCallback(chunk.ToString(), mode);
        _endCheckState = complete ? HtmlDataMode.None : mode;
    }

    /// <summary>In raw text, script or RCDATA: whether the <c>&lt;</c> at the cursor starts the element's end tag.</summary>
    private bool TryRawTextEnd(ref HtmlDataMode mode)
    {
        var j = 1;
        if (mode == HtmlDataMode.Script && Nxt(j) == '!')
        {
            if (Nxt(2) == '-' && Nxt(3) == '-')
                mode = HtmlDataMode.ScriptEsc1;
            return false;
        }
        var solidus = false;
        if (Nxt(j) == '/')
        {
            j++;
            solidus = true;
        }
        if (!solidus && mode != HtmlDataMode.ScriptEsc1)
            return false;
        var name = Name ?? string.Empty;
        var i = 0;
        while (_pos + j < _s.Length && i < name.Length && name[i] == (_s[_pos + j] | 0x20))
        {
            i++;
            j++;
        }
        if (i != name.Length || _pos + j >= _s.Length)
            return false;
        var c = _s[_pos + j];
        if (c != '>' && c != '/' && !IsWs(c))
            return false;
        if (mode == HtmlDataMode.ScriptEsc1 && !solidus)
        {
            mode = HtmlDataMode.ScriptEsc2;
            return false;
        }
        if (mode == HtmlDataMode.ScriptEsc2)
        {
            mode = HtmlDataMode.ScriptEsc1;
            return false;
        }
        return true;
    }

    /// <summary>htmlCharDataSAXCallback with <c>keepBlanks</c> on (PHP's default).</summary>
    private void CharDataCallback(string text, HtmlDataMode mode)
    {
        if (mode is HtmlDataMode.None or HtmlDataMode.Rcdata)
        {
            if (Name is null or "html" or "head")
            {
                var i = 0;
                while (i < text.Length && IsWs(text[i]))
                    i++;
                if (i > 0)
                {
                    Text(text[..i], LxKind.Text);
                    text = text[i..];
                }
                if (text.Length == 0)
                    return;
                StartCharData();
            }
            Text(text, LxKind.Text);
        }
        else
        {
            Text(text, LxKind.Preserve);
        }
    }
}

/// <summary>
/// A port of libxml2 2.15's HTML serializer (HTMLtree.c, <c>htmlNodeDumpInternal</c>) with formatting on and no
/// encoding, as PHP's <c>DOMDocument::saveHTML($node)</c> calls it with <c>formatOutput = true</c>.
/// </summary>
internal static class LibxmlHtmlWriter
{
    private static readonly HashSet<string> BooleanAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "checked", "compact", "declare", "defer", "disabled", "ismap", "multiple", "nohref", "noresize", "noshade",
        "nowrap", "readonly", "selected",
    };

    public static bool IsBooleanAttribute(string name) => BooleanAttributes.Contains(name);

    /// <summary><c>CssToInlineStyles::getHtmlFromDocument</c>: the DOCTYPE line, a newline, then the root element.</summary>
    public static string WriteDocument(LxNode document)
    {
        var root = document.Children.FirstOrDefault(static n => n.Kind == LxKind.Element)
            ?? throw new InvalidOperationException("Failed to get HTML from empty document.");
        var html = new StringBuilder();
        WriteNode(html, root);
        var body = html.ToString().Trim(PhpTrim);

        // The document without its root element: the DTD line, the other top-level nodes, a newline.
        var rest = new StringBuilder();
        if (document.Doctype is { } doctype)
        {
            rest.Append("<!DOCTYPE ").Append(doctype.Name);
            if (doctype.PublicId is not null)
            {
                rest.Append(" PUBLIC ");
                QuotedString(rest, doctype.PublicId);
                if (doctype.SystemId is not null)
                {
                    rest.Append(' ');
                    QuotedString(rest, doctype.SystemId);
                }
            }
            else if (doctype.SystemId is not null && doctype.SystemId != "about:legacy-compat")
            {
                rest.Append(" SYSTEM ");
                QuotedString(rest, doctype.SystemId);
            }
            rest.Append(">\n");
        }
        var others = document.Children.Where(n => n != root).ToList();
        if (others.Count == 0)
        {
            if (document.Doctype is null)
                rest.Append('\n');
        }
        else
        {
            foreach (var node in others)
                WriteNode(rest, node);
        }
        rest.Append('\n');
        var doctypeText = rest.ToString().Trim(PhpTrim);
        if (doctypeText == "<!DOCTYPE html>")
            doctypeText = "<!doctype html>";
        return doctypeText + "\n" + body;
    }

    /// <summary>PHP's <c>trim</c> characters.</summary>
    internal static readonly char[] PhpTrim = [' ', '\t', '\n', '\r', '\0', '\v'];

    private static void QuotedString(StringBuilder output, string value)
    {
        // xmlOutputBufferWriteQuotedString
        if (value.Contains('"'))
        {
            if (value.Contains('\''))
            {
                output.Append('"').Append(value.Replace("\"", "&quot;")).Append('"');
                return;
            }
            output.Append('\'').Append(value).Append('\'');
            return;
        }
        output.Append('"').Append(value).Append('"');
    }

    /// <summary>htmlNodeDumpInternal with <c>format = 1</c>.</summary>
    public static void WriteNode(StringBuilder buf, LxNode start)
    {
        var root = start;
        var cur = start;
        var parent = start.Parent;
        var isRaw = false;
        while (true)
        {
            var descended = false;
            switch (cur.Kind)
            {
                case LxKind.Document:
                    if (cur.Children.Count > 0)
                    {
                        parent = cur;
                        cur = cur.Children[0];
                        descended = true;
                    }
                    else
                    {
                        buf.Append('\n');
                    }
                    break;

                case LxKind.Element:
                    {
                        var info = LibxmlHtmlParser.Lookup(cur.Name);
                        buf.Append('<').Append(cur.Name);
                        foreach (var attribute in cur.Attributes)
                            WriteAttribute(buf, attribute, cur);
                        if (info is { Empty: true })
                        {
                            buf.Append('>');
                        }
                        else if (cur.Children.Count == 0)
                        {
                            buf.Append("></").Append(cur.Name).Append('>');
                        }
                        else
                        {
                            buf.Append('>');
                            var first = cur.Children[0];
                            if (info is { IsInline: false } && first.Kind != LxKind.Text && cur.Children.Count > 1 && cur.Name.Length > 0 && cur.Name[0] != 'p')
                                buf.Append('\n');
                            if (info is { } i && i.DataMode >= HtmlDataMode.RawText)
                                isRaw = true;
                            parent = cur;
                            cur = first;
                            descended = true;
                            break;
                        }
                        var next = cur.Next;
                        if (next is not null && info is { IsInline: false } && next.Kind != LxKind.Text
                            && parent is not null && parent.Kind == LxKind.Element && parent.Name.Length > 0 && parent.Name[0] != 'p')
                            buf.Append('\n');
                        break;
                    }

                case LxKind.Text:
                    if (isRaw)
                        buf.Append(cur.Content);
                    else
                        EscapeText(buf, cur.Content!.ToString(), attribute: false);
                    break;

                case LxKind.Preserve:
                    buf.Append(cur.Content);
                    break;

                case LxKind.Comment:
                    buf.Append("<!--").Append(cur.Content).Append("-->");
                    break;
            }
            if (descended)
                continue;

            while (true)
            {
                if (cur == root)
                    return;
                var next = cur.Next;
                if (next is not null)
                {
                    cur = next;
                    break;
                }
                isRaw = false;
                cur = parent!;
                parent = cur.Parent;
                if (cur.Kind == LxKind.Document)
                {
                    buf.Append('\n');
                    continue;
                }
                var info = LibxmlHtmlParser.Lookup(cur.Name);
                var last = cur.Last!;
                if (info is { IsInline: false } && last.Kind != LxKind.Text && cur.Children.Count > 1 && cur.Name.Length > 0 && cur.Name[0] != 'p')
                    buf.Append('\n');
                buf.Append("</").Append(cur.Name).Append('>');
                var sibling = cur.Next;
                if (info is { IsInline: false } && sibling is not null && sibling.Kind != LxKind.Text
                    && parent is not null && parent.Kind == LxKind.Element && parent.Name.Length > 0 && parent.Name[0] != 'p')
                    buf.Append('\n');
            }
        }
    }

    private static void WriteAttribute(StringBuilder buf, LxAttribute attribute, LxNode element)
    {
        buf.Append(' ').Append(attribute.Name);
        if (attribute.Value is null || IsBooleanAttribute(attribute.Name))
            return;
        buf.Append("=\"");
        var isUri = attribute.Name.Equals("href", StringComparison.OrdinalIgnoreCase)
            || attribute.Name.Equals("action", StringComparison.OrdinalIgnoreCase)
            || attribute.Name.Equals("src", StringComparison.OrdinalIgnoreCase)
            || (attribute.Name.Equals("name", StringComparison.OrdinalIgnoreCase) && element.Name.Equals("a", StringComparison.OrdinalIgnoreCase));
        if (isUri)
            SerializeUri(buf, attribute.Value);
        else
            EscapeText(buf, attribute.Value, attribute: true);
        buf.Append('"');
    }

    /// <summary>htmlSerializeUri: leading whitespace as is, then spaces, controls and non-ASCII bytes %-escaped.</summary>
    private static void SerializeUri(StringBuilder buf, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var i = 0;
        while (i < bytes.Length && bytes[i] is (byte)' ' or >= 9 and <= 13 && bytes[i] != 11)
            buf.Append((char)bytes[i++]);
        for (; i < bytes.Length; i++)
        {
            var c = bytes[i];
            if (c > 0x20 && c < 0x7F && c != '"' && c != '&')
                buf.Append((char)c);
            else if (c == '"')
                buf.Append("&quot;");
            else if (c == '&')
                buf.Append("&amp;");
            else
                buf.Append('%').Append("0123456789ABCDEF"[c >> 4]).Append("0123456789ABCDEF"[c & 0x0F]);
        }
    }

    /// <summary>xmlSerializeText with <c>XML_ESCAPE_HTML</c> (and <c>XML_ESCAPE_ATTR</c> for attributes).</summary>
    private static void EscapeText(StringBuilder buf, string text, bool attribute)
    {
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': buf.Append("&amp;"); break;
                case '<': buf.Append("&lt;"); break;
                case '>': buf.Append("&gt;"); break;
                case '"' when attribute: buf.Append("&quot;"); break;
                default: buf.Append(c); break;
            }
        }
    }
}
