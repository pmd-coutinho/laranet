using System;
using System.Collections.Generic;
using System.Text;

namespace LaraNet.Generators.Views;

/// <summary>Where in the HTML an echo or a directive is written, as far as the template's literal text tells.</summary>
internal enum HtmlContext
{
    /// <summary>Element content, or the content of style, textarea and title.</summary>
    Text,
    /// <summary>Inside a start tag, between attributes: <c>&lt;div {{ Attributes }}&gt;</c>.</summary>
    Tag,
    /// <summary>An attribute value without quotes: <c>&lt;div class={{ x }}&gt;</c>.</summary>
    UnquotedAttribute,
    /// <summary>Inside <c>name="..."</c>.</summary>
    DoubleQuotedAttribute,
    /// <summary>Inside <c>name='...'</c>.</summary>
    SingleQuotedAttribute,
    /// <summary>The content of a JavaScript script element.</summary>
    Script,
    /// <summary>Inside an HTML comment.</summary>
    Comment,
}

internal static class HtmlContextExtensions
{
    /// <summary>Inside a start tag: between attributes or in an attribute value.</summary>
    public static bool IsInTag(this HtmlContext context) => context is HtmlContext.Tag or HtmlContext.UnquotedAttribute
        or HtmlContext.DoubleQuotedAttribute or HtmlContext.SingleQuotedAttribute;

    public static bool IsQuotedAttribute(this HtmlContext context)
        => context is HtmlContext.DoubleQuotedAttribute or HtmlContext.SingleQuotedAttribute;

    public static string Describe(this HtmlContext context) => context switch
    {
        HtmlContext.Tag => "between a tag's attributes",
        HtmlContext.UnquotedAttribute => "in an unquoted attribute value",
        HtmlContext.DoubleQuotedAttribute or HtmlContext.SingleQuotedAttribute => "in an attribute value",
        HtmlContext.Script => "in a script element",
        HtmlContext.Comment => "in a comment",
        _ => "in text",
    };
}

/// <summary>
/// A small HTML tokenizer state machine fed with the template's literal text, in order. It follows the HTML
/// tokenizer closely enough to tell the context of each echo: text, a tag, a quoted or unquoted attribute value,
/// a script element or a comment. Output of echoes is assumed not to change the state, which holds for encoded
/// output; <c>{!! !!}</c> is trusted HTML and is not tracked. The lexer takes <see cref="Save"/> snapshots to
/// track each branch of a conditional, and each section, slot and push body, on its own.
/// </summary>
internal sealed class HtmlContextTracker
{
    internal enum State
    {
        Data,
        TagOpen,
        EndTagOpen,
        TagName,
        BeforeAttributeName,
        AttributeName,
        AfterAttributeName,
        BeforeAttributeValue,
        DoubleQuoted,
        SingleQuoted,
        Unquoted,
        MarkupDeclaration,
        CommentStart,
        CommentStartDash,
        Comment,
        CommentEndDash,
        CommentEnd,
        CommentEndBang,
        BogusComment,
        RawText,
    }

    /// <summary>The whole tracker state, so a branch can start from the same place as its siblings.</summary>
    internal readonly struct Snapshot
    {
        internal Snapshot(State state, string tagName, bool endTag, string? rawTextEnd, bool rawIsScript, int rawMatch,
            bool markupDash, string attributeName, string attributeValue, string? scriptType, Element? open, bool slash,
            bool startTagFlag)
        {
            Open = open;
            Slash = slash;
            StartTagFlag = startTagFlag;
            StateValue = state;
            TagName = tagName;
            EndTag = endTag;
            RawTextEnd = rawTextEnd;
            RawIsScript = rawIsScript;
            RawMatch = rawMatch;
            MarkupDash = markupDash;
            AttributeName = attributeName;
            AttributeValue = attributeValue;
            ScriptType = scriptType;
        }

        internal State StateValue { get; }
        internal string TagName { get; }
        internal bool EndTag { get; }
        internal string? RawTextEnd { get; }
        internal bool RawIsScript { get; }
        internal int RawMatch { get; }
        internal bool MarkupDash { get; }
        internal string AttributeName { get; }
        internal string AttributeValue { get; }
        internal string? ScriptType { get; }
        internal Element? Open { get; }
        internal bool Slash { get; }
        internal bool StartTagFlag { get; }

        /// <summary>
        /// The context that decides how output is written, plus the raw-text element it is in and the open SVG or
        /// MathML elements (whose namespace decides whether title, style and script hold text or markup).
        /// </summary>
        public (HtmlContext, string?, string) Key => (ContextOf(StateValue, RawIsScript), RawTextEnd, Element.PathOf(Open));

        /// <summary>Plain text in the HTML namespace, outside any tag, comment, raw-text element, SVG or MathML.</summary>
        public bool IsData => StateValue == State.Data && Open is null;

        public HtmlContext Context => ContextOf(StateValue, RawIsScript);
    }

    private readonly StringBuilder _tagName = new();
    private readonly StringBuilder _attributeName = new();
    private readonly StringBuilder _attributeValue = new();
    private State _state = State.Data;
    private bool _endTag;
    private string? _rawTextEnd;
    private bool _rawIsScript;
    private int _rawMatch = -1;
    private bool _markupDash;
    private string? _scriptType;
    // Foreign content (SVG, MathML): the elements open since the outermost <svg> or <math>, innermost first. Null in
    // plain HTML. Only tracked while inside foreign content, because only there does it change the tokenizer.
    private Element? _open;
    // The previous character inside a tag was '/', so a '>' now closes a self-closing tag.
    private bool _slash;
    // The tag being read is a start tag that leaves foreign content (<font> with color, face or size), or an
    // annotation-xml whose encoding makes it an HTML integration point.
    private bool _startTagFlag;

    public HtmlContext Context => ContextOf(_state, _rawIsScript);

    /// <summary>The raw-text or RCDATA element (style, textarea, title, script) the position is inside, if any.</summary>
    public string? RawTextElement => _state == State.RawText ? _rawTextEnd : null;

    /// <summary>Where the tracker is, for messages: the context, or the open SVG or MathML element in text.</summary>
    public string DescribePosition()
    {
        if (_state == State.Data && _open is not null)
        {
            var outer = _open;
            while (outer.Parent is not null)
                outer = outer.Parent;
            return $"inside <{outer.Name}> (opened and not closed)";
        }
        return Context.Describe();
    }

    public Snapshot Save() => new(_state, _tagName.ToString(), _endTag, _rawTextEnd, _rawIsScript, _rawMatch, _markupDash,
        _attributeName.ToString(), _attributeValue.ToString(), _scriptType, _open, _slash, _startTagFlag);

    public void Restore(Snapshot snapshot)
    {
        _state = snapshot.StateValue;
        _tagName.Clear().Append(snapshot.TagName);
        _endTag = snapshot.EndTag;
        _rawTextEnd = snapshot.RawTextEnd;
        _rawIsScript = snapshot.RawIsScript;
        _rawMatch = snapshot.RawMatch;
        _markupDash = snapshot.MarkupDash;
        _attributeName.Clear().Append(snapshot.AttributeName);
        _attributeValue.Clear().Append(snapshot.AttributeValue);
        _scriptType = snapshot.ScriptType;
        _open = snapshot.Open;
        _slash = snapshot.Slash;
        _startTagFlag = snapshot.StartTagFlag;
    }

    /// <summary>Starts over in text, as for a section, slot or push body.</summary>
    public void Reset() => Restore(new Snapshot(State.Data, string.Empty, false, null, false, -1, false, string.Empty, string.Empty, null,
        null, false, false));

    private static HtmlContext ContextOf(State state, bool rawIsScript) => state switch
    {
        State.TagName or State.BeforeAttributeName or State.AttributeName or State.AfterAttributeName => HtmlContext.Tag,
        State.BeforeAttributeValue or State.Unquoted => HtmlContext.UnquotedAttribute,
        State.DoubleQuoted => HtmlContext.DoubleQuotedAttribute,
        State.SingleQuoted => HtmlContext.SingleQuotedAttribute,
        State.MarkupDeclaration or State.CommentStart or State.CommentStartDash or State.Comment or State.CommentEndDash
            or State.CommentEnd or State.CommentEndBang or State.BogusComment => HtmlContext.Comment,
        State.RawText => rawIsScript ? HtmlContext.Script : HtmlContext.Text,
        _ => HtmlContext.Text,
    };

    /// <summary>An echo written right after <c>name=</c> starts an unquoted value; later text continues it.</summary>
    public void AfterOutput()
    {
        if (_state == State.BeforeAttributeValue)
            _state = State.Unquoted;
    }

    public void Feed(string text)
    {
        foreach (var c in text)
            Feed(c);
    }

    public void Feed(char c)
    {
        var slash = _slash;
        if (_state is State.TagName or State.BeforeAttributeName or State.AttributeName or State.AfterAttributeName)
            _slash = c == '/';
        else
            _slash = false;
        switch (_state)
        {
            case State.Data:
                if (c == '<')
                    _state = State.TagOpen;
                return;
            case State.TagOpen:
                if (IsAsciiLetter(c))
                {
                    StartTag(c, endTag: false);
                }
                else if (c == '/')
                {
                    _state = State.EndTagOpen;
                }
                else if (c == '!')
                {
                    _state = State.MarkupDeclaration;
                    _markupDash = false;
                }
                else if (c == '?')
                {
                    _state = State.BogusComment;
                }
                else
                {
                    _state = c == '<' ? State.TagOpen : State.Data;
                }
                return;
            case State.EndTagOpen:
                if (IsAsciiLetter(c))
                    StartTag(c, endTag: true);
                else
                    _state = c == '>' ? State.Data : State.BogusComment;
                return;
            case State.TagName:
                if (IsSpace(c) || c == '/')
                    _state = State.BeforeAttributeName;
                else if (c == '>')
                    EndTag(slash);
                else
                    _tagName.Append(char.ToLowerInvariant(c));
                return;
            case State.BeforeAttributeName:
                if (IsSpace(c) || c == '/')
                    return;
                if (c == '>')
                {
                    EndTag(slash);
                }
                else
                {
                    _state = State.AttributeName;
                    _attributeName.Clear().Append(char.ToLowerInvariant(c));
                }
                return;
            case State.AttributeName:
                if (IsSpace(c))
                {
                    _state = State.AfterAttributeName;
                }
                else if (c == '/')
                {
                    AttributeDone(hasValue: false);
                    _state = State.BeforeAttributeName;
                }
                else if (c == '=')
                {
                    _state = State.BeforeAttributeValue;
                    _attributeValue.Clear();
                }
                else if (c == '>')
                {
                    AttributeDone(hasValue: false);
                    EndTag(slash);
                }
                else
                {
                    _attributeName.Append(char.ToLowerInvariant(c));
                }
                return;
            case State.AfterAttributeName:
                if (IsSpace(c))
                    return;
                if (c == '=')
                {
                    _state = State.BeforeAttributeValue;
                    _attributeValue.Clear();
                    return;
                }
                AttributeDone(hasValue: false);
                if (c == '>')
                {
                    EndTag(slash);
                }
                else if (c == '/')
                {
                    _state = State.BeforeAttributeName;
                }
                else
                {
                    _state = State.AttributeName;
                    _attributeName.Clear().Append(char.ToLowerInvariant(c));
                }
                return;
            case State.BeforeAttributeValue:
                if (IsSpace(c))
                    return;
                if (c == '"')
                {
                    _state = State.DoubleQuoted;
                }
                else if (c == '\'')
                {
                    _state = State.SingleQuoted;
                }
                else if (c == '>')
                {
                    AttributeDone(hasValue: true);
                    EndTag(slash);
                }
                else
                {
                    _state = State.Unquoted;
                    _attributeValue.Append(c);
                }
                return;
            case State.DoubleQuoted:
            case State.SingleQuoted:
                if (c == (_state == State.DoubleQuoted ? '"' : '\''))
                {
                    AttributeDone(hasValue: true);
                    _state = State.BeforeAttributeName;
                }
                else
                {
                    _attributeValue.Append(c);
                }
                return;
            case State.Unquoted:
                if (IsSpace(c))
                {
                    AttributeDone(hasValue: true);
                    _state = State.BeforeAttributeName;
                }
                else if (c == '>')
                {
                    AttributeDone(hasValue: true);
                    EndTag(slash);
                }
                else
                {
                    _attributeValue.Append(c);
                }
                return;
            // Comments follow the HTML standard's comment states, so <!-->, <!---> and --!> close a comment.
            case State.MarkupDeclaration:
                if (c == '-' && !_markupDash)
                {
                    _markupDash = true;
                    return;
                }
                if (c == '-')
                {
                    _state = State.CommentStart;
                    return;
                }
                // <!DOCTYPE ...>, <![CDATA[ ...> and <!-x are bogus comments, which end at the next '>'.
                _state = c == '>' ? State.Data : State.BogusComment;
                return;
            case State.CommentStart:
                _state = c switch
                {
                    '-' => State.CommentStartDash,
                    '>' => State.Data, // <!--> (abrupt closing of an empty comment)
                    _ => State.Comment,
                };
                return;
            case State.CommentStartDash:
                _state = c switch
                {
                    '-' => State.CommentEnd,
                    '>' => State.Data, // <!--->
                    _ => State.Comment,
                };
                return;
            case State.Comment:
                if (c == '-')
                    _state = State.CommentEndDash;
                return;
            case State.CommentEndDash:
                _state = c == '-' ? State.CommentEnd : State.Comment;
                return;
            case State.CommentEnd:
                _state = c switch
                {
                    '>' => State.Data,
                    '!' => State.CommentEndBang,
                    '-' => State.CommentEnd,
                    _ => State.Comment,
                };
                return;
            case State.CommentEndBang:
                _state = c switch
                {
                    '-' => State.CommentEndDash,
                    '>' => State.Data, // --!>
                    _ => State.Comment,
                };
                return;
            case State.BogusComment:
                if (c == '>')
                    _state = State.Data;
                return;
            case State.RawText:
                FeedRawText(c);
                return;
        }
    }

    private void FeedRawText(char c)
    {
        var end = _rawTextEnd!;
        if (_rawMatch < 0)
        {
            if (c == '<')
                _rawMatch = 0;
            return;
        }
        if (_rawMatch == 0)
        {
            _rawMatch = c == '/' ? 1 : c == '<' ? 0 : -1;
            return;
        }
        var index = _rawMatch - 1;
        if (index < end.Length)
        {
            _rawMatch = char.ToLowerInvariant(c) == end[index] ? _rawMatch + 1 : c == '<' ? 0 : -1;
            return;
        }
        // The whole name matched: a space, '/' or '>' makes it the end tag.
        if (IsSpace(c) || c == '/' || c == '>')
        {
            _rawMatch = -1;
            _rawTextEnd = null;
            _rawIsScript = false;
            _endTag = true;
            _tagName.Clear().Append(end);
            if (c == '>')
                EndTag(selfClosing: false);
            else
                _state = State.BeforeAttributeName;
            return;
        }
        _rawMatch = c == '<' ? 0 : -1;
    }

    private void StartTag(char first, bool endTag)
    {
        _endTag = endTag;
        _scriptType = null;
        _startTagFlag = false;
        _tagName.Clear().Append(char.ToLowerInvariant(first));
        _state = State.TagName;
    }

    private void AttributeDone(bool hasValue)
    {
        var tag = _tagName.ToString();
        var attribute = _attributeName.ToString();
        if (!_endTag && tag == "script" && attribute == "type")
            _scriptType = hasValue ? _attributeValue.ToString() : string.Empty;
        // <font color|face|size> leaves foreign content; annotation-xml with an HTML encoding is an integration point.
        if (!_endTag && tag == "font" && attribute is "color" or "face" or "size")
            _startTagFlag = true;
        if (!_endTag && tag == "annotation-xml" && attribute == "encoding" && hasValue
            && _attributeValue.ToString().Trim().ToLowerInvariant() is "text/html" or "application/xhtml+xml")
            _startTagFlag = true;
        _attributeName.Clear();
        _attributeValue.Clear();
    }

    private void EndTag(bool selfClosing)
    {
        var name = _tagName.ToString();
        _state = State.Data;
        if (_endTag)
        {
            CloseElement(name);
            return;
        }
        if (InForeignContent)
        {
            // The HTML standard's rules for a start tag in foreign content: a few HTML elements leave it; any other
            // tag is an SVG or MathML element, whose content is markup even for title, style and script.
            if (BreaksOutOfForeignContent(name, _startTagFlag))
            {
                while (_open is not null && _open.Namespace != Namespace.Html && !_open.IsIntegrationPoint)
                    _open = _open.Parent;
            }
            else
            {
                if (!selfClosing)
                    _open = new Element(name, _open!.Namespace, _startTagFlag, _open);
                return;
            }
        }
        // HTML rules (plain HTML, or an integration point such as SVG's foreignObject, desc or title).
        if (name is "svg" or "math")
        {
            if (!selfClosing)
                _open = new Element(name, name == "svg" ? Namespace.Svg : Namespace.MathMl, false, _open);
            return;
        }
        if (_open is not null && !IsVoid(name))
            _open = new Element(name, Namespace.Html, false, _open);
        if (name is "script" or "style" or "textarea" or "title")
        {
            // A script whose type is not JavaScript (Vue's text/x-template, text/html) holds markup that a library
            // parses later as HTML, so its content is tracked as HTML.
            if (name == "script" && !IsJavaScriptType(_scriptType))
                return;
            _state = State.RawText;
            _rawTextEnd = name;
            _rawIsScript = name == "script";
            _rawMatch = -1;
        }
    }

    /// <summary>
    /// Inside SVG or MathML and not at an integration point: the HTML standard tokenizes title, style, script and
    /// textarea there as markup, not as raw text.
    /// </summary>
    private bool InForeignContent => _open is { Namespace: not Namespace.Html, IsIntegrationPoint: false };

    private void CloseElement(string name)
    {
        if (_open is null)
            return;
        // </br> and </p> in foreign content leave it, as their start tags would.
        if (InForeignContent && name is "br" or "p")
        {
            while (_open is not null && _open.Namespace != Namespace.Html && !_open.IsIntegrationPoint)
                _open = _open.Parent;
            return;
        }
        for (var element = _open; element is not null; element = element.Parent)
        {
            if (element.Name == name)
            {
                _open = element.Parent;
                return;
            }
        }
    }

    private static bool BreaksOutOfForeignContent(string name, bool fontWithAttributes) => name switch
    {
        "b" or "big" or "blockquote" or "body" or "br" or "center" or "code" or "dd" or "div" or "dl" or "dt" or "em"
            or "embed" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "head" or "hr" or "i" or "img" or "li"
            or "listing" or "menu" or "meta" or "nobr" or "ol" or "p" or "pre" or "ruby" or "s" or "small" or "span"
            or "strong" or "strike" or "sub" or "sup" or "table" or "tt" or "u" or "ul" or "var" => true,
        "font" => fontWithAttributes,
        _ => false,
    };

    private static bool IsVoid(string name) => name is "area" or "base" or "br" or "col" or "embed" or "hr" or "img"
        or "input" or "link" or "meta" or "source" or "track" or "wbr" or "param" or "keygen";

    internal enum Namespace
    {
        Html,
        Svg,
        MathMl,
    }

    /// <summary>An open element inside foreign content, innermost first. Immutable, so snapshots share it.</summary>
    internal sealed class Element
    {
        internal Element(string name, Namespace ns, bool flag, Element? parent)
        {
            // An <svg> start tag inside MathML (in annotation-xml) is SVG.
            Name = name;
            Namespace = name == "svg" ? Namespace.Svg : name == "math" ? Namespace.MathMl : ns;
            Parent = parent;
            IsIntegrationPoint = Namespace switch
            {
                // HTML integration points: their content is tokenized as HTML.
                Namespace.Svg => name is "foreignobject" or "desc" or "title",
                // MathML text integration points, and annotation-xml with an HTML encoding.
                Namespace.MathMl => name is "mi" or "mo" or "mn" or "ms" or "mtext" || (name == "annotation-xml" && flag),
                _ => false,
            };
        }

        internal string Name { get; }
        internal Namespace Namespace { get; }
        internal bool IsIntegrationPoint { get; }
        internal Element? Parent { get; }

        internal static string PathOf(Element? element)
        {
            if (element is null)
                return string.Empty;
            var names = new List<string>();
            for (; element is not null; element = element.Parent)
                names.Add(element.Name);
            names.Reverse();
            return string.Join("/", names);
        }
    }

    /// <summary>The script types a browser runs as JavaScript, per the HTML standard, plus module and importmap.</summary>
    private static bool IsJavaScriptType(string? type)
    {
        if (type is null)
            return true;
        var value = type.Trim().ToLowerInvariant();
        var semicolon = value.IndexOf(';');
        if (semicolon >= 0)
            value = value.Substring(0, semicolon).Trim();
        return value switch
        {
            "" or "module" or "importmap" or "speculationrules" => true,
            "application/ecmascript" or "application/javascript" or "application/x-ecmascript" or "application/x-javascript"
                or "text/ecmascript" or "text/javascript" or "text/javascript1.0" or "text/javascript1.1" or "text/javascript1.2"
                or "text/javascript1.3" or "text/javascript1.4" or "text/javascript1.5" or "text/jscript" or "text/livescript"
                or "text/x-ecmascript" or "text/x-javascript" => true,
            // JSON data blocks are not run, and not parsed as HTML either: keep them as raw text.
            "application/json" or "application/ld+json" => true,
            _ => false,
        };
    }

    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';
}
