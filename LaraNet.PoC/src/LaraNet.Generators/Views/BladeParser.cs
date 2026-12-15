using System;
using System.Collections.Generic;
using System.Text;

namespace LaraNet.Generators.Views;

/// <summary>The parsed template: its nodes, syntax errors and the declarations found at the top level.</summary>
internal sealed class BladeDocument
{
    public List<BladeNode> Nodes { get; } = [];

    public List<BladeError> Errors { get; } = [];

    public DirectiveNode? Model { get; set; }

    public DirectiveNode? Props { get; set; }

    public DirectiveNode? Extends { get; set; }

    public List<DirectiveNode> Uses { get; } = [];
}

/// <summary>
/// Parses the LaraNet Blade dialect in two steps: a lexer that splits the text into text, echoes, directives and
/// component tags, and a builder that nests the block directives. Every node keeps its offsets in the template.
/// </summary>
internal static class BladeParser
{
    public static BladeDocument Parse(string text)
    {
        var lexer = new Lexer(text);
        var tokens = lexer.Run();
        var builder = new Builder(text, tokens, lexer.Errors);
        return builder.Build();
    }

    // ---------------------------------------------------------------------------------------------- tokens

    private enum TokenKind
    {
        Text,
        Echo,
        RawEcho,
        Directive,
        ComponentOpen,
        ComponentClose,
        SlotOpen,
        SlotClose,
    }

    private sealed class Token
    {
        public TokenKind Kind;
        public int Start;
        public int End;
        public string Text = string.Empty;
        public string Name = string.Empty;
        public int NameStart;
        public Code? Arguments;
        public Code Expression;
        public List<ComponentAttribute>? Attributes;
        public bool SelfClosing;
        public HtmlContext Context;
        public string? RawElement;
        public string? Helper;
    }

    // ---------------------------------------------------------------------------------------------- lexer

    private sealed class Lexer
    {
        private readonly string _s;
        private readonly List<Token> _tokens = [];
        private readonly StringBuilder _text = new();
        private readonly HtmlContextTracker _html = new();
        private readonly List<ContextFrame> _frames = [];
        private int _textStart = -1;

        public Lexer(string s) => _s = s;

        public List<BladeError> Errors { get; } = [];

        public List<Token> Run()
        {
            var s = _s;
            var i = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '{' && At(i, "{{--"))
                {
                    var end = s.IndexOf("--}}", i + 4, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        Error(BladeErrorKind.Syntax, "The comment is not closed: add --}}", i, 4);
                        return Finish(s.Length);
                    }
                    FlushText(i);
                    i = end + 4;
                    continue;
                }
                if (c == '{' && At(i, "{{"))
                {
                    i = LexEcho(i, raw: false);
                    continue;
                }
                if (c == '{' && At(i, "{!!"))
                {
                    i = LexEcho(i, raw: true);
                    continue;
                }
                if (c == '@')
                {
                    i = LexAt(i);
                    continue;
                }
                if (c == '<' && (At(i, "<x-") || At(i, "</x-")))
                {
                    var nameStart = i + (s[i + 1] == '/' ? 4 : 3);
                    if (nameStart < s.Length && IsNameStart(s[nameStart]))
                    {
                        i = LexComponentTag(i, nameStart, closing: s[i + 1] == '/');
                        continue;
                    }
                }
                AppendText(i, c);
                i++;
            }
            return Finish(s.Length);
        }

        private List<Token> Finish(int end)
        {
            FlushText(end);
            // Another template continues where this one ends (an include, a layout's caller, a component's caller),
            // and is tracked from text. So a template must end in text too.
            if (_frames.Count == 0 && !_html.Save().IsData)
            {
                Error(BladeErrorKind.UnsafeContext,
                    $"The template ends {_html.DescribePosition()}, but the template that includes or calls it continues as text. Close the tag, attribute, comment or element (including <svg> and <math>)", Math.Max(end - 1, 0), 1);
            }
            return _tokens;
        }

        // ------------------------------------------------------------------------------------------ context frames

        private enum FrameKind
        {
            Conditional,
            Loop,
            Body,
        }

        /// <summary>
        /// An open block for context tracking. A conditional's branches all start from <see cref="Start"/> and must end in
        /// the same context; a loop body must end where it starts, because it runs again; a section, push, component
        /// or slot body is tracked from text and must end in text, because it is written somewhere else.
        /// </summary>
        private sealed class ContextFrame
        {
            public ContextFrame(FrameKind kind, string name, HtmlContextTracker.Snapshot start, int position)
            {
                Kind = kind;
                Name = name;
                Start = start;
                Position = position;
            }

            public FrameKind Kind { get; }
            public string Name { get; }
            public HtmlContextTracker.Snapshot Start { get; }
            public int Position { get; }
            public List<HtmlContextTracker.Snapshot> BranchEnds { get; } = [];
            public bool HasElse { get; set; }
        }

        private void OpenFrame(FrameKind kind, string name, int position)
        {
            _frames.Add(new ContextFrame(kind, name, _html.Save(), position));
            if (kind == FrameKind.Body)
                _html.Reset();
        }

        private ContextFrame? FindFrame(Func<ContextFrame, bool> match)
        {
            for (var i = _frames.Count - 1; i >= 0; i--)
            {
                if (match(_frames[i]))
                {
                    // Frames above it were not closed; the builder reports that. Drop them.
                    var frame = _frames[i];
                    _frames.RemoveRange(i + 1, _frames.Count - i - 1);
                    return frame;
                }
            }
            return null;
        }

        private void CloseFrame(ContextFrame frame) => _frames.Remove(frame);

        /// <summary>Applies a directive to the context frames: opens, separates or closes a block.</summary>
        private void TrackBlocks(string name, Code? arguments, int start, int end)
        {
            switch (name)
            {
                case "if":
                case "unless":
                case "isset":
                case "hasSection":
                case "sectionMissing":
                case "error":
                case "auth":
                case "guest":
                case "can":
                case "cannot":
                    OpenFrame(FrameKind.Conditional, name, start);
                    return;
                case "foreach":
                case "forelse":
                case "for":
                case "while":
                    OpenFrame(FrameKind.Loop, name, start);
                    return;
                case "section":
                    // The inline form @section('name', value) has no body.
                    if (arguments is { } args && TrySplitName(args, "section", [], out _, out var inline) && inline is null)
                        OpenFrame(FrameKind.Body, "@section", start);
                    return;
                case "push":
                case "prepend":
                    OpenFrame(FrameKind.Body, "@" + name, start);
                    return;
                case "elseif":
                case "else":
                {
                    var frame = FindFrame(static f => f.Kind == FrameKind.Conditional);
                    if (frame is null)
                        return;
                    frame.BranchEnds.Add(_html.Save());
                    frame.HasElse |= name == "else";
                    _html.Restore(frame.Start);
                    return;
                }
                case "empty":
                {
                    var frame = FindFrame(static f => f.Kind == FrameKind.Loop && f.Name == "forelse");
                    if (frame is null)
                        return;
                    CheckLoopBody(frame, start, end);
                    _html.Restore(frame.Start);
                    frame.HasElse = true;
                    return;
                }
                case "endif":
                case "endunless":
                case "endisset":
                case "enderror":
                case "endauth":
                case "endguest":
                case "endcan":
                case "endcannot":
                {
                    var frame = FindFrame(static f => f.Kind == FrameKind.Conditional);
                    if (frame is null)
                        return;
                    CloseFrame(frame);
                    frame.BranchEnds.Add(_html.Save());
                    if (!frame.HasElse)
                        frame.BranchEnds.Add(frame.Start); // The branch that writes nothing.
                    var first = frame.BranchEnds[0];
                    foreach (var other in frame.BranchEnds)
                    {
                        if (other.Key != first.Key)
                        {
                            Error(BladeErrorKind.UnsafeContext,
                                $"The branches of @{frame.Name} end in different HTML contexts ({first.Context.Describe()} and {other.Context.Describe()}), so the output after @{name} would be encoded for the wrong one. End every branch in the same place",
                                start, end - start);
                            break;
                        }
                    }
                    return;
                }
                case "endforeach":
                case "endfor":
                case "endwhile":
                case "endforelse":
                {
                    var loopName = name.Substring(3);
                    var frame = FindFrame(f => f.Kind == FrameKind.Loop && f.Name == loopName);
                    if (frame is null)
                        return;
                    CloseFrame(frame);
                    CheckLoopBody(frame, start, end);
                    return;
                }
                case "endsection":
                case "show":
                case "stop":
                    CloseBody(static f => f.Name == "@section", start, end);
                    return;
                case "endpush":
                case "endprepend":
                {
                    var opener = "@" + name.Substring(3);
                    CloseBody(f => f.Name == opener, start, end);
                    return;
                }
            }
        }

        private void CheckLoopBody(ContextFrame frame, int start, int end)
        {
            if (_html.Save().Key == frame.Start.Key)
                return;
            Error(BladeErrorKind.UnsafeContext,
                $"The body of @{frame.Name} starts {frame.Start.Context.Describe()} and ends {_html.Context.Describe()}; it runs again from where it ends. End the body in the same place it starts",
                start, end - start);
        }

        private void CloseBody(Func<ContextFrame, bool> match, int start, int end)
        {
            var frame = FindFrame(f => f.Kind == FrameKind.Body && match(f));
            if (frame is null)
                return;
            CloseFrame(frame);
            if (!_html.Save().IsData)
            {
                Error(BladeErrorKind.UnsafeContext,
                    $"The {frame.Name} content ends {_html.DescribePosition()}, but it is written into text elsewhere. Close the tag, attribute, comment or element inside the {frame.Name}",
                    start, end - start);
            }
            _html.Restore(frame.Start);
        }

        private bool At(int i, string value) => string.CompareOrdinal(_s, i, value, 0, value.Length) == 0;

        private void AppendText(int i, char c)
        {
            if (_textStart < 0)
                _textStart = i;
            _text.Append(c);
            _html.Feed(c);
        }

        private void AppendText(int i, string value)
        {
            if (_textStart < 0)
                _textStart = i;
            _text.Append(value);
            _html.Feed(value);
        }

        private void FlushText(int end)
        {
            if (_textStart < 0)
                return;
            _tokens.Add(new Token { Kind = TokenKind.Text, Start = _textStart, End = end, Text = _text.ToString() });
            _text.Clear();
            _textStart = -1;
        }

        private void Error(BladeErrorKind kind, string message, int start, int length)
            => Errors.Add(new BladeError(kind, message, start, length));

        private int LexEcho(int i, bool raw)
        {
            var open = raw ? 3 : 2;
            var end = raw ? FindRawEchoEnd(_s, i + open) : FindEchoEnd(_s, i + open);
            if (end < 0)
            {
                Error(BladeErrorKind.Syntax, raw ? "The raw echo is not closed: add !!}" : "The echo is not closed: add }}", i, open);
                FlushText(i);
                return _s.Length;
            }
            FlushText(i);
            var expression = new Code(_s.Substring(i + open, end - i - open), i + open).Trim();
            var close = end + (raw ? 3 : 2);
            if (expression.IsBlank)
                Error(BladeErrorKind.Syntax, raw ? "The raw echo {!! !!} is empty" : "The echo {{ }} is empty", i, close - i);
            _tokens.Add(new Token { Kind = raw ? TokenKind.RawEcho : TokenKind.Echo, Start = i, End = close, Expression = expression, Context = _html.Context });
            _html.AfterOutput();
            return close;
        }

        private int LexAt(int i)
        {
            var s = _s;
            // @{{ ... }} and @{!! ... !!} are written as they are, without the @ (for Vue and Alpine).
            if (At(i, "@{{") || At(i, "@{!!"))
            {
                var raw = At(i, "@{!!");
                var open = raw ? 4 : 3;
                var end = raw ? FindRawEchoEnd(s, i + open) : FindEchoEnd(s, i + open);
                if (end < 0)
                {
                    Error(BladeErrorKind.Syntax, "The escaped echo is not closed", i, open);
                    AppendText(i, s.Substring(i + 1));
                    return s.Length;
                }
                var close = end + (raw ? 3 : 2);
                AppendText(i, s.Substring(i + 1, close - i - 1));
                return close;
            }

            // @@name writes @name.
            if (At(i, "@@"))
            {
                var identEnd = ReadIdentifier(s, i + 2);
                if (identEnd > i + 2)
                {
                    AppendText(i, s.Substring(i + 1, identEnd - i - 1));
                    return identEnd;
                }
                AppendText(i, "@@");
                return i + 2;
            }

            var nameEnd = ReadIdentifier(s, i + 1);
            // After a word character only a known directive counts (</li>x@endforeach); anything else is text, as in
            // Blade (user@example.com). Blade treats every word@name as text; see the dialect specification.
            if (i > 0 && IsWordChar(s[i - 1]) &&
                !BladeDirectives.Supported.ContainsKey(s.Substring(i + 1, nameEnd - i - 1)))
            {
                AppendText(i, '@');
                return i + 1;
            }

            if (nameEnd == i + 1)
            {
                AppendText(i, '@');
                return i + 1;
            }

            // @click="...", @click.prevent="...", @update:value="...": Alpine and Vue attributes stay text. A comment's
            // end right after a name (<!--@if(x)...@endif-->) is not an attribute, so the name stays a directive.
            if (nameEnd < s.Length && s[nameEnd] is '.' or ':' or '-' or '='
                && string.CompareOrdinal(s, nameEnd, "-->", 0, 3) != 0)
            {
                AppendText(i, '@');
                return i + 1;
            }

            var name = s.Substring(i + 1, nameEnd - i - 1);
            if (BladeDirectives.Supported.TryGetValue(name, out var mode))
            {
                if (name == "verbatim")
                    return LexVerbatim(i, nameEnd);
                return LexDirective(i, name, nameEnd, mode);
            }

            if (BladeDirectives.CssAtRules.Contains(name))
            {
                AppendText(i, '@');
                return i + 1;
            }

            var message = BladeDirectives.LeftOut.TryGetValue(name, out var reason)
                ? $"Blade directive '@{name}' is not supported by the LaraNet dialect: {reason}"
                : $"Unknown directive '@{name}'. Write @@{name} for the literal text";
            Error(BladeErrorKind.UnknownDirective, message, i, nameEnd - i);
            // Skip its arguments so they do not produce more errors.
            FlushText(i);
            var next = SkipArguments(nameEnd, out _);
            return SwallowNewline(next < 0 ? nameEnd : next);
        }

        private int LexDirective(int i, string name, int nameEnd, BladeDirectives.Arguments mode)
        {
            FlushText(i);
            Code? arguments = null;
            var end = nameEnd;
            if (mode != BladeDirectives.Arguments.None)
            {
                var close = SkipArguments(nameEnd, out var open);
                if (open < 0)
                {
                    if (mode == BladeDirectives.Arguments.Required)
                        Error(BladeErrorKind.Syntax, $"'@{name}' needs arguments in parentheses, for example @{name}(...)", i, nameEnd - i);
                }
                else if (close < 0)
                {
                    Error(BladeErrorKind.Syntax, $"The arguments of '@{name}' are not closed: add )", open, 1);
                    _tokens.Add(new Token { Kind = TokenKind.Directive, Start = i, End = _s.Length, Name = name, NameStart = i + 1 });
                    return _s.Length;
                }
                else
                {
                    arguments = new Code(_s.Substring(open + 1, close - open - 2), open + 1);
                    end = close;
                    if (arguments.Value.IsBlank && mode == BladeDirectives.Arguments.Required)
                        Error(BladeErrorKind.Syntax, $"'@{name}' needs arguments", i, end - i);
                }
            }
            if (name is "lang" or "choice")
            {
                // M14: @lang('key', ...) is {{ __("key", ...) }} and @choice('key', n, ...) is {{ trans_choice("key", n, ...) }}:
                // an encoded echo of the helper call, with Blade's single-quoted key accepted.
                var helperArguments = arguments is { } a ? DoubleQuoteFirstArgument(a) : new Code(string.Empty, end);
                _tokens.Add(new Token { Kind = TokenKind.Echo, Start = i, End = end, Expression = helperArguments, Context = _html.Context, Helper = name == "lang" ? "__" : "trans_choice" });
                _html.AfterOutput();
                return end;
            }
            _tokens.Add(new Token { Kind = TokenKind.Directive, Start = i, End = end, Name = name, NameStart = i + 1, Arguments = arguments, Context = _html.Context, RawElement = _html.RawTextElement });
            if (name is "json" or "yield" or "include" or "stack" or "parent")
                _html.AfterOutput();
            TrackBlocks(name, arguments, i, end);
            return SwallowNewline(end);
        }

        /// <summary>
        /// Blade writes <c>@lang('messages.welcome')</c>; in C# that is a character literal. A first argument in single
        /// quotes is read as PHP reads it (<c>\'</c> is a quote, <c>\\</c> a backslash, any other backslash is
        /// itself) and written as the same string in double quotes. Without a double quote or backslash inside, the
        /// length is unchanged, so every position still maps to the template; with one, each escape added moves the
        /// columns after the key by one character.
        /// </summary>
        private static Code DoubleQuoteFirstArgument(Code arguments)
        {
            var text = arguments.Text;
            var start = 0;
            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;
            if (start >= text.Length || text[start] != '\'')
                return arguments;
            var literal = new StringBuilder("\"");
            var close = -1;
            for (var k = start + 1; k < text.Length; k++)
            {
                var c = text[k];
                if (c == '\\' && k + 1 < text.Length && text[k + 1] is '\'' or '\\')
                {
                    c = text[++k];
                }
                else if (c == '\'')
                {
                    close = k;
                    break;
                }
                literal.Append(c switch { '"' => "\\\"", '\\' => "\\\\", _ => c.ToString() });
            }
            if (close < 0)
                return arguments;
            literal.Append('"');
            return new Code(text.Substring(0, start) + literal + text.Substring(close + 1), arguments.Start);
        }

        /// <summary>Returns the index after the closing ')' (or -1 when unclosed); <paramref name="open"/> is -1 when there are no arguments.</summary>
        private int SkipArguments(int index, out int open)
        {
            var k = index;
            while (k < _s.Length && _s[k] is ' ' or '\t')
                k++;
            if (k >= _s.Length || _s[k] != '(')
            {
                open = -1;
                return index;
            }
            open = k;
            var close = FindClosing(_s, k);
            return close < 0 ? -1 : close + 1;
        }

        private int LexVerbatim(int i, int nameEnd)
        {
            FlushText(i);
            var start = SwallowNewline(nameEnd);
            var end = _s.IndexOf("@endverbatim", start, StringComparison.Ordinal);
            if (end < 0)
            {
                Error(BladeErrorKind.Syntax, "@verbatim is not closed: add @endverbatim", i, nameEnd - i);
                AppendText(start, _s.Substring(start));
                return _s.Length;
            }
            if (end > start)
            {
                _tokens.Add(new Token { Kind = TokenKind.Text, Start = start, End = end, Text = _s.Substring(start, end - start) });
                _html.Feed(_s.Substring(start, end - start));
            }
            return SwallowNewline(end + "@endverbatim".Length);
        }

        // Like PHP after a Blade directive, one newline right after a directive is not output.
        private int SwallowNewline(int index)
        {
            if (index < _s.Length && _s[index] == '\n')
                return index + 1;
            if (index + 1 < _s.Length && _s[index] == '\r' && _s[index + 1] == '\n')
                return index + 2;
            return index;
        }

        private int LexComponentTag(int i, int nameStart, bool closing)
        {
            FlushText(i);
            var s = _s;
            var nameEnd = nameStart;
            while (nameEnd < s.Length && IsNameChar(s[nameEnd]))
                nameEnd++;
            var name = s.Substring(nameStart, nameEnd - nameStart);
            var isSlot = name == "slot" || name.StartsWith("slot:", StringComparison.Ordinal);
            var slotName = name.StartsWith("slot:", StringComparison.Ordinal) ? name.Substring(5) : string.Empty;

            if (closing)
            {
                var k = nameEnd;
                while (k < s.Length && char.IsWhiteSpace(s[k]))
                    k++;
                if (k >= s.Length || s[k] != '>')
                {
                    Error(BladeErrorKind.Syntax, $"The closing tag </x-{name}> is not closed: add >", i, nameEnd - i);
                    return nameEnd;
                }
                _tokens.Add(new Token
                {
                    Kind = isSlot ? TokenKind.SlotClose : TokenKind.ComponentClose,
                    Start = i,
                    End = k + 1,
                    Name = isSlot ? slotName : name,
                    NameStart = nameStart,
                });
                var bodyName = isSlot ? "<x-slot>" : $"<x-{name}>";
                CloseBody(f => f.Name == bodyName, i, k + 1);
                return k + 1;
            }

            var attributes = new List<ComponentAttribute>();
            var j = nameEnd;
            var selfClosing = false;
            while (true)
            {
                while (j < s.Length && char.IsWhiteSpace(s[j]))
                    j++;
                if (j >= s.Length)
                {
                    Error(BladeErrorKind.Syntax, $"The tag <x-{name}> is not closed: add > or />", i, nameEnd - i);
                    return s.Length;
                }
                if (At(j, "/>"))
                {
                    selfClosing = true;
                    j += 2;
                    break;
                }
                if (s[j] == '>')
                {
                    j++;
                    break;
                }
                if (At(j, "{{"))
                {
                    var echoEnd = FindEchoEnd(s, j + 2);
                    Error(BladeErrorKind.Syntax, "{{ }} cannot be written between a component's attributes; pass attributes by name", j, 2);
                    j = echoEnd < 0 ? s.Length : echoEnd + 2;
                    continue;
                }
                var attrStart = j;
                while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] is not ('=' or '>' or '"' or '\'') && !At(j, "/>"))
                    j++;
                if (j == attrStart)
                {
                    Error(BladeErrorKind.Syntax, $"Unexpected '{s[j]}' in the tag <x-{name}>", j, 1);
                    j++;
                    continue;
                }
                var rawName = s.Substring(attrStart, j - attrStart);
                var k = j;
                while (k < s.Length && char.IsWhiteSpace(s[k]))
                    k++;
                if (k < s.Length && s[k] == '=')
                {
                    k++;
                    while (k < s.Length && char.IsWhiteSpace(s[k]))
                        k++;
                    if (k >= s.Length || s[k] is not ('"' or '\''))
                    {
                        Error(BladeErrorKind.Syntax, $"The value of '{rawName}' must be quoted", attrStart, j - attrStart);
                        j = k;
                        continue;
                    }
                    var quote = s[k];
                    var valueEnd = s.IndexOf(quote, k + 1);
                    if (valueEnd < 0)
                    {
                        Error(BladeErrorKind.Syntax, $"The value of '{rawName}' is not closed: add {quote}", k, 1);
                        return s.Length;
                    }
                    var value = new Code(s.Substring(k + 1, valueEnd - k - 1), k + 1);
                    attributes.Add(MakeAttribute(rawName, attrStart, value));
                    j = valueEnd + 1;
                }
                else
                {
                    attributes.Add(new ComponentAttribute(rawName, attrStart, AttributeKind.Flag, new Code(string.Empty, j), []));
                }
            }

            if (isSlot && slotName.Length == 0)
            {
                foreach (var attribute in attributes)
                {
                    if (attribute.Name == "name" && attribute.Kind == AttributeKind.Static)
                        slotName = attribute.Value.Text;
                }
                attributes.RemoveAll(static a => a.Name == "name" && a.Kind == AttributeKind.Static);
                if (slotName.Length == 0)
                    Error(BladeErrorKind.Syntax, "A slot needs a name: <x-slot:name> or <x-slot name=\"name\">", i, nameEnd - i);
            }

            _tokens.Add(new Token
            {
                Kind = isSlot ? TokenKind.SlotOpen : TokenKind.ComponentOpen,
                Start = i,
                End = j,
                Name = isSlot ? slotName : name,
                NameStart = isSlot && name.Length > 5 ? nameStart + 5 : nameStart,
                Attributes = attributes,
                SelfClosing = selfClosing,
                Context = _html.Context,
            });
            // The content between the tags is a slot: written by the component, wherever it puts it, so it is
            // tracked from text.
            if (!selfClosing)
                OpenFrame(FrameKind.Body, isSlot ? "<x-slot>" : $"<x-{name}>", i);
            return j;
        }

        private ComponentAttribute MakeAttribute(string rawName, int nameStart, Code value)
        {
            if (rawName.StartsWith("::", StringComparison.Ordinal))
            {
                // ::name="..." passes ':name' through as text (Vue bindings).
                return new ComponentAttribute(rawName.Substring(1), nameStart, AttributeKind.Static, value, [value.Text]);
            }
            if (rawName.StartsWith(":", StringComparison.Ordinal))
            {
                var expression = value.Trim();
                if (expression.IsBlank)
                    Error(BladeErrorKind.Syntax, $"The bound attribute '{rawName}' has no expression", nameStart, rawName.Length);
                return new ComponentAttribute(rawName.Substring(1), nameStart + 1, AttributeKind.Bound, expression, []);
            }

            // A static value may interpolate {{ expression }}. @{{ }} is written as it is (for Vue and Alpine) and
            // {{-- --}} is a comment, as in template text.
            var parts = new List<object>();
            var text = value.Text;
            var position = 0;
            var literal = new StringBuilder();
            while (position < text.Length)
            {
                var open = text.IndexOf("{{", position, StringComparison.Ordinal);
                if (open < 0)
                {
                    literal.Append(text, position, text.Length - position);
                    break;
                }
                if (open > position && text[open - 1] == '@')
                {
                    literal.Append(text, position, open - 1 - position);
                    var end = FindEchoEnd(text, open + 2);
                    if (end < 0)
                    {
                        Error(BladeErrorKind.Syntax, "The escaped echo is not closed", value.Start + open - 1, 3);
                        literal.Append(text, open, text.Length - open);
                        break;
                    }
                    literal.Append(text, open, end + 2 - open);
                    position = end + 2;
                    continue;
                }
                literal.Append(text, position, open - position);
                if (string.CompareOrdinal(text, open, "{{--", 0, 4) == 0)
                {
                    var end = text.IndexOf("--}}", open + 4, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        Error(BladeErrorKind.Syntax, "The comment is not closed: add --}}", value.Start + open, 4);
                        break;
                    }
                    position = end + 4;
                    continue;
                }
                var close = FindEchoEnd(text, open + 2);
                if (close < 0)
                {
                    Error(BladeErrorKind.Syntax, "The echo is not closed: add }}", value.Start + open, 2);
                    break;
                }
                var expression = value.Slice(open + 2, close - open - 2).Trim();
                if (expression.IsBlank)
                    Error(BladeErrorKind.Syntax, "The echo {{ }} is empty", value.Start + open, close + 2 - open);
                if (literal.Length > 0)
                {
                    parts.Add(literal.ToString());
                    literal.Clear();
                }
                parts.Add(expression);
                position = close + 2;
            }
            if (literal.Length > 0)
                parts.Add(literal.ToString());
            return new ComponentAttribute(rawName, nameStart, AttributeKind.Static, value, parts);
        }
    }

    // ---------------------------------------------------------------------------------------------- scanning helpers

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IsNameStart(char c) => char.IsLetterOrDigit(c);

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ':';

    private static int ReadIdentifier(string s, int i)
    {
        if (i >= s.Length || !(char.IsLetter(s[i]) || s[i] == '_'))
            return i;
        var j = i + 1;
        while (j < s.Length && IsWordChar(s[j]))
            j++;
        return j;
    }

    /// <summary>The index of the '}}' that closes an echo opened before <paramref name="i"/>, skipping C# strings and braces.</summary>
    internal static int FindEchoEnd(string s, int i)
    {
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (IsStringStart(s, i))
            {
                i = SkipString(s, i);
                if (i < 0)
                    return -1;
                continue;
            }
            if (IsBlockComment(s, i))
            {
                i = SkipBlockComment(s, i);
                if (i < 0)
                    return -1;
                continue;
            }
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                if (depth == 0)
                    return i + 1 < s.Length && s[i + 1] == '}' ? i : -1;
                depth--;
            }
            i++;
        }
        return -1;
    }

    private static int FindRawEchoEnd(string s, int i)
    {
        while (i < s.Length)
        {
            if (IsStringStart(s, i))
            {
                i = SkipString(s, i);
                if (i < 0)
                    return -1;
                continue;
            }
            if (IsBlockComment(s, i))
            {
                i = SkipBlockComment(s, i);
                if (i < 0)
                    return -1;
                continue;
            }
            if (string.CompareOrdinal(s, i, "!!}", 0, 3) == 0)
                return i;
            i++;
        }
        return -1;
    }

    /// <summary>The index of the bracket that closes the one at <paramref name="open"/>, skipping C# strings.</summary>
    internal static int FindClosing(string s, int open)
    {
        var stack = new Stack<char>();
        var i = open;
        while (i < s.Length)
        {
            var c = s[i];
            if (IsStringStart(s, i))
            {
                i = SkipString(s, i);
                if (i < 0)
                    return -1;
                continue;
            }
            if (IsBlockComment(s, i))
            {
                i = SkipBlockComment(s, i);
                if (i < 0)
                    return -1;
                continue;
            }
            switch (c)
            {
                case '(':
                    stack.Push(')');
                    break;
                case '[':
                    stack.Push(']');
                    break;
                case '{':
                    stack.Push('}');
                    break;
                case ')' or ']' or '}':
                    if (stack.Count == 0 || stack.Pop() != c)
                        return -1;
                    if (stack.Count == 0)
                        return i;
                    break;
            }
            i++;
        }
        return -1;
    }

    /// <summary>A C# <c>/* */</c> comment starts at <paramref name="i"/>. Its text cannot close an echo or a bracket.</summary>
    private static bool IsBlockComment(string s, int i) => s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*';

    private static int SkipBlockComment(string s, int i)
    {
        var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
        return end < 0 ? -1 : end + 2;
    }

    private static bool IsStringStart(string s, int i)
    {
        var c = s[i];
        if (c is '"' or '\'')
            return true;
        if (c is '@' or '$')
        {
            var j = i;
            while (j < s.Length && s[j] is '@' or '$')
                j++;
            return j < s.Length && s[j] == '"' && j - i <= 3;
        }
        return false;
    }

    /// <summary>Skips a C# string or char literal starting at <paramref name="i"/>; -1 when it is not closed.</summary>
    internal static int SkipString(string s, int i)
    {
        var verbatim = false;
        var interpolated = 0;
        while (s[i] is '@' or '$')
        {
            if (s[i] == '@')
                verbatim = true;
            else
                interpolated++;
            i++;
        }
        var quote = s[i];
        if (quote == '"' && string.CompareOrdinal(s, i, "\"\"\"", 0, 3) == 0)
        {
            // Raw string literal: as many quotes close it as opened it.
            var count = 0;
            while (i + count < s.Length && s[i + count] == '"')
                count++;
            var close = s.IndexOf(new string('"', count), i + count, StringComparison.Ordinal);
            return close < 0 ? -1 : close + count;
        }
        i++;
        while (i < s.Length)
        {
            var c = s[i];
            if (!verbatim && c == '\\')
            {
                i += 2;
                continue;
            }
            if (c == quote)
            {
                if (verbatim && i + 1 < s.Length && s[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            if (interpolated > 0 && c == '{')
            {
                if (i + 1 < s.Length && s[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                var close = FindClosing(s, i);
                if (close < 0)
                    return -1;
                i = close + 1;
                continue;
            }
            if (!verbatim && c == '\n')
                return -1;
            i++;
        }
        return -1;
    }

    /// <summary>
    /// Splits <c>'name', rest</c>: the first argument must be a quoted name. Returns false (and reports) when it is not.
    /// </summary>
    internal static bool TrySplitName(Code arguments, string directive, List<BladeError> errors, out string name, out Code? rest)
    {
        name = string.Empty;
        rest = null;
        var trimmed = arguments.Trim();
        var text = trimmed.Text;
        if (text.Length < 2 || text[0] is not ('\'' or '"'))
        {
            errors.Add(new BladeError(BladeErrorKind.Syntax, $"'@{directive}' needs a quoted name first, for example @{directive}('content')", arguments.Start, Math.Max(arguments.Text.Length, 1)));
            return false;
        }
        var close = text.IndexOf(text[0], 1);
        if (close < 0)
        {
            errors.Add(new BladeError(BladeErrorKind.Syntax, $"The name in '@{directive}' is not closed", trimmed.Start, 1));
            return false;
        }
        name = text.Substring(1, close - 1);
        var after = close + 1;
        while (after < text.Length && char.IsWhiteSpace(text[after]))
            after++;
        if (after >= text.Length)
            return ValidName(name, directive, trimmed, errors);
        if (text[after] != ',')
        {
            errors.Add(new BladeError(BladeErrorKind.Syntax, $"Expected ',' or ')' after the name in '@{directive}'", trimmed.Start + after, 1));
            return false;
        }
        var restCode = trimmed.Slice(after + 1, text.Length - after - 1).Trim();
        if (restCode.IsBlank)
        {
            errors.Add(new BladeError(BladeErrorKind.Syntax, $"Expected an expression after ',' in '@{directive}'", trimmed.Start + after, 1));
            return false;
        }
        rest = restCode;
        return ValidName(name, directive, trimmed, errors);
    }

    private static bool ValidName(string name, string directive, Code arguments, List<BladeError> errors)
    {
        if (name.Length > 0)
            return true;
        errors.Add(new BladeError(BladeErrorKind.Syntax, $"The name in '@{directive}' is empty", arguments.Start, arguments.Text.Length));
        return false;
    }

    // ---------------------------------------------------------------------------------------------- tree builder

    private sealed class Builder
    {
        private readonly string _source;
        private readonly List<Token> _tokens;
        private readonly BladeDocument _document = new();
        private int _index;
        private int _loopDepth;
        private int _sectionDepth;
        // Every enclosing loop, component, slot and push, for where @section and @stack may appear.
        private int _anyLoopDepth;
        private int _componentDepth;
        private int _pushDepth;

        public Builder(string source, List<Token> tokens, List<BladeError> lexErrors)
        {
            _source = source;
            _tokens = tokens;
            _document.Errors.AddRange(lexErrors);
        }

        public BladeDocument Build()
        {
            var open = new List<string>();
            ParseInto(_document.Nodes, open, topLevel: true);
            _document.Errors.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            return _document;
        }

        private void Error(BladeErrorKind kind, string message, int start, int length)
            => _document.Errors.Add(new BladeError(kind, message, start, length));

        /// <summary>
        /// Parses nodes until a closer of an open block (left unconsumed) or the end. <paramref name="open"/> holds the
        /// closers each enclosing block accepts, innermost last.
        /// </summary>
        private Token? ParseInto(List<BladeNode> nodes, List<string> open, bool topLevel = false)
        {
            while (_index < _tokens.Count)
            {
                var token = _tokens[_index];
                switch (token.Kind)
                {
                    case TokenKind.Text:
                        _index++;
                        nodes.Add(new TextNode(token.Text, token.Start, token.End));
                        break;
                    case TokenKind.Echo:
                    case TokenKind.RawEcho:
                        _index++;
                        nodes.Add(new EchoNode(token.Expression, token.Kind == TokenKind.RawEcho, token.Start, token.End) { Context = token.Context, Helper = token.Helper });
                        break;
                    case TokenKind.ComponentClose:
                    case TokenKind.SlotClose:
                        if (Accepts(open, token))
                            return token;
                        _index++;
                        Error(BladeErrorKind.Syntax, token.Kind == TokenKind.SlotClose
                            ? "</x-slot> without an open <x-slot>"
                            : $"</x-{token.Name}> without an open <x-{token.Name}>", token.Start, token.End - token.Start);
                        break;
                    case TokenKind.ComponentOpen:
                        _index++;
                        nodes.Add(ParseComponent(token, open));
                        break;
                    case TokenKind.SlotOpen:
                        _index++;
                        if (!Contains(open, "component"))
                            Error(BladeErrorKind.Placement, "<x-slot> is only valid directly inside a component", token.Start, token.End - token.Start);
                        nodes.Add(ParseSlot(token, open));
                        break;
                    case TokenKind.Directive:
                        if (BladeDirectives.Closers.Contains(token.Name))
                        {
                            if (Accepts(open, token))
                                return token;
                            _index++;
                            Error(BladeErrorKind.Syntax, UnexpectedCloser(token.Name), token.Start, token.End - token.Start);
                            break;
                        }
                        _index++;
                        var node = ParseDirective(token, open, topLevel);
                        if (node is not null)
                            nodes.Add(node);
                        break;
                }
            }
            return null;
        }

        private static string UnexpectedCloser(string name) => name switch
        {
            "else" or "elseif" or "endif" => $"'@{name}' without an open @if",
            "empty" => "'@empty' is only valid inside @forelse (the conditional @empty(...) form is not supported; use @if)",
            "show" or "stop" or "endsection" => $"'@{name}' without an open @section",
            _ => $"'@{name}' without a matching opening directive",
        };

        private static bool Contains(List<string> open, string closer)
        {
            foreach (var entry in open)
            {
                if (entry == closer)
                    return true;
            }
            return false;
        }

        // Is the token a closer for any open block? Component closes are matched by name.
        private static bool Accepts(List<string> open, Token token)
        {
            var key = token.Kind switch
            {
                TokenKind.ComponentClose => "</x-" + token.Name,
                TokenKind.SlotClose => "</x-slot",
                _ => token.Name,
            };
            foreach (var entry in open)
            {
                foreach (var closer in entry.Split('|'))
                {
                    if (closer == key)
                        return true;
                }
            }
            return false;
        }

        /// <summary>Parses a block body that ends with one of <paramref name="closers"/>; returns the closer or null (and reports) when unclosed.</summary>
        private Token? ParseBody(List<BladeNode> body, List<string> open, string closers, Token opener, string description)
        {
            open.Add(closers);
            var end = ParseInto(body, open);
            open.RemoveAt(open.Count - 1);
            var accepted = end is not null && Array.IndexOf(closers.Split('|'), CloserKey(end)) >= 0;
            if (!accepted)
            {
                Error(BladeErrorKind.Syntax, $"{description} is not closed", opener.Start, Math.Max(opener.End - opener.Start, 1));
                return null;
            }
            _index++;
            return end;
        }

        private static string CloserKey(Token token) => token.Kind switch
        {
            TokenKind.ComponentClose => "</x-" + token.Name,
            TokenKind.SlotClose => "</x-slot",
            _ => token.Name,
        };

        private BladeNode? ParseDirective(Token token, List<string> open, bool topLevel)
        {
            var args = token.Arguments;
            switch (token.Name)
            {
                case "if":
                case "unless":
                case "isset":
                case "hasSection":
                case "sectionMissing":
                case "error":
                case "auth":
                case "guest":
                case "can":
                case "cannot":
                    return ParseConditional(token, open);
                case "foreach":
                case "forelse":
                    return ParseForeach(token, open);
                case "for":
                case "while":
                {
                    var loop = new LoopNode(token.Name, args ?? new Code(string.Empty, token.End), token.Start);
                    _loopDepth++;
                    _anyLoopDepth++;
                    var end = ParseBody(loop.Body, open, "end" + token.Name, token, $"@{token.Name}");
                    _anyLoopDepth--;
                    _loopDepth--;
                    loop.End = end?.End ?? _source.Length;
                    return loop;
                }
                case "section":
                    return ParseSection(token, open);
                case "push":
                case "prepend":
                {
                    if (args is null || !TrySplitName(args.Value, token.Name, _document.Errors, out var stack, out var rest))
                        return SkipBlock(token, open, "end" + token.Name);
                    if (rest is not null)
                        Error(BladeErrorKind.Syntax, $"'@{token.Name}' takes only a stack name", rest.Value.Start, rest.Value.Text.Length);
                    var push = new PushNode(stack, token.Name == "prepend", token.Start);
                    var savedLoop = _loopDepth;
                    _loopDepth = 0;
                    _pushDepth++;
                    var end = ParseBody(push.Body, open, "end" + token.Name, token, $"@{token.Name}('{stack}')");
                    _pushDepth--;
                    _loopDepth = savedLoop;
                    push.End = end?.End ?? _source.Length;
                    return push;
                }
                case "model":
                case "props":
                case "use":
                case "extends":
                {
                    var node = new DirectiveNode(token.Name, args, token.Start, token.End) { Context = token.Context, RawElement = token.RawElement };
                    if (!topLevel)
                    {
                        Error(BladeErrorKind.Placement, $"'@{token.Name}' must be at the top level of the template, outside any block", token.Start, token.End - token.Start);
                        return null;
                    }
                    switch (token.Name)
                    {
                        case "model":
                            if (_document.Model is not null)
                                Error(BladeErrorKind.Placement, "A template declares one @model", token.Start, token.End - token.Start);
                            else
                                _document.Model = node;
                            break;
                        case "props":
                            if (_document.Props is not null)
                                Error(BladeErrorKind.Placement, "A component declares one @props", token.Start, token.End - token.Start);
                            else
                                _document.Props = node;
                            break;
                        case "extends":
                            if (_document.Extends is not null)
                                Error(BladeErrorKind.Placement, "A template extends one layout", token.Start, token.End - token.Start);
                            else
                                _document.Extends = node;
                            break;
                        default:
                            _document.Uses.Add(node);
                            break;
                    }
                    return null;
                }
                case "parent":
                    if (_sectionDepth == 0)
                        Error(BladeErrorKind.Placement, "'@parent' is only valid inside @section", token.Start, token.End - token.Start);
                    return new DirectiveNode(token.Name, args, token.Start, token.End) { Context = token.Context, RawElement = token.RawElement };
                case "break":
                case "continue":
                    if (_loopDepth == 0)
                        Error(BladeErrorKind.Placement, $"'@{token.Name}' is only valid inside a loop of the same template block", token.Start, token.End - token.Start);
                    return new DirectiveNode(token.Name, args, token.Start, token.End) { Context = token.Context, RawElement = token.RawElement };
                case "stack":
                    if (_pushDepth > 0)
                        Error(BladeErrorKind.Placement, "'@stack' cannot be used inside @push or @prepend: a stack cannot contain another stack", token.Start, token.End - token.Start);
                    return new DirectiveNode(token.Name, args, token.Start, token.End) { Context = token.Context, RawElement = token.RawElement };
                default:
                    return new DirectiveNode(token.Name, args, token.Start, token.End) { Context = token.Context, RawElement = token.RawElement };
            }
        }

        private BladeNode? SkipBlock(Token token, List<string> open, string closer)
        {
            var ignored = new List<BladeNode>();
            ParseBody(ignored, open, closer, token, $"@{token.Name}");
            return null;
        }

        private BladeNode ParseConditional(Token token, List<string> open)
        {
            var node = new ConditionalNode(token.Start);
            var closer = token.Name switch
            {
                "unless" => "endunless",
                "isset" => "endisset",
                "error" => "enderror",
                "auth" => "endauth",
                "guest" => "endguest",
                "can" => "endcan",
                "cannot" => "endcannot",
                _ => "endif",
            };
            var branch = new Branch(token.Name, token.Arguments, token.Start);
            node.Branches.Add(branch);
            var opener = token;
            var sawElse = false;
            while (true)
            {
                var closers = sawElse ? closer : token.Name == "if" ? "elseif|else|endif" : "else|" + closer;
                var end = ParseBody(branch.Body, open, closers, opener, $"@{token.Name}");
                if (end is null)
                {
                    node.End = _source.Length;
                    return node;
                }
                if (end.Name == closer)
                {
                    node.End = end.End;
                    return node;
                }
                sawElse = end.Name == "else";
                branch = new Branch(end.Name, end.Arguments, end.Start);
                node.Branches.Add(branch);
                opener = end;
            }
        }

        private BladeNode ParseForeach(Token token, List<string> open)
        {
            var isForelse = token.Name == "forelse";
            var node = new ForeachNode(token.Arguments ?? new Code(string.Empty, token.End), isForelse, token.Start);
            _loopDepth++;
            _anyLoopDepth++;
            var end = ParseBody(node.Body, open, isForelse ? "empty|endforelse" : "endforeach", token, $"@{token.Name}");
            _anyLoopDepth--;
            _loopDepth--;
            if (end is not null && end.Name == "empty")
            {
                node.Empty = [];
                end = ParseBody(node.Empty, open, "endforelse", end, "@forelse");
            }
            node.End = end?.End ?? _source.Length;
            return node;
        }

        private BladeNode? ParseSection(Token token, List<string> open)
        {
            Code? inline = null;
            var name = string.Empty;
            if (token.Arguments is null || !TrySplitName(token.Arguments.Value, "section", _document.Errors, out name, out inline))
                return SkipBlock(token, open, "endsection|show|stop");
            var section = new SectionNode(name, inline, token.Start) { Context = token.Context };
            // A section renders later, when a layout yields it, so it is not allowed where its content would depend
            // on state that has changed by then (a loop) or where Blade would define it at a different time.
            var placement = _sectionDepth > 0 ? "inside another @section: define each section at the top level of the view"
                : _anyLoopDepth > 0 ? "inside a loop: a section renders once, when the layout yields it; loop inside the section instead"
                : _componentDepth > 0 ? "inside a component or slot: pass the content to the component instead"
                : _pushDepth > 0 ? "inside @push or @prepend"
                : null;
            if (placement is not null)
                Error(BladeErrorKind.Placement, $"@section('{name}') cannot be {placement}", token.Start, token.End - token.Start);
            if (inline is not null)
            {
                section.End = token.End;
                return section;
            }
            var savedLoop = _loopDepth;
            _loopDepth = 0;
            _sectionDepth++;
            var end = ParseBody(section.Body, open, "endsection|show|stop", token, $"@section('{name}')");
            _sectionDepth--;
            _loopDepth = savedLoop;
            section.Show = end?.Name == "show";
            section.End = end?.End ?? _source.Length;
            return section;
        }

        private BladeNode ParseComponent(Token token, List<string> open)
        {
            var node = new ComponentNode(token.Name, token.Attributes ?? [], token.Start, token.End) { TagEnd = token.End, Context = token.Context };
            if (token.SelfClosing)
                return node;
            var savedLoop = _loopDepth;
            _loopDepth = 0;
            open.Add("component");
            _componentDepth++;
            var end = ParseBody(node.Children, open, "</x-" + token.Name, token, $"<x-{token.Name}>");
            _componentDepth--;
            open.RemoveAt(open.Count - 1);
            _loopDepth = savedLoop;
            node.End = end?.End ?? _source.Length;
            return node;
        }

        private BladeNode ParseSlot(Token token, List<string> open)
        {
            var node = new SlotNode(token.Name, token.NameStart, token.Attributes ?? [], token.Start, token.End);
            if (token.SelfClosing)
                return node;
            var savedLoop = _loopDepth;
            _loopDepth = 0;
            // A slot's content cannot hold another slot of the same component.
            var savedOpen = new List<string>(open);
            open.RemoveAll(static o => o == "component");
            _componentDepth++;
            var end = ParseBody(node.Body, open, "</x-slot", token, $"<x-slot:{token.Name}>");
            _componentDepth--;
            open.Clear();
            open.AddRange(savedOpen);
            _loopDepth = savedLoop;
            if (end is not null && end.Name.Length > 0 && end.Name != token.Name)
                Error(BladeErrorKind.Syntax, $"</x-slot:{end.Name}> closes <x-slot:{token.Name}>", end.Start, end.End - end.Start);
            node.End = end?.End ?? _source.Length;
            return node;
        }
    }
}
