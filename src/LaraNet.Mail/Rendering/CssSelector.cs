// Ported from Symfony CssSelector (symfony/css-selector), MIT License, Copyright (c) 2004-present Fabien Potencier.
// See THIRD-PARTY-NOTICES.md.
using System.Text;

namespace LaraNet.Mail.Rendering;

internal sealed class CssSelectorException(string message) : Exception(message);

/// <summary>
/// CSS selectors with the meaning Symfony's <c>CssSelectorConverter</c> (HTML mode) gives them when
/// <c>CssToInlineStyles</c> turns them into XPath: what it rejects throws <see cref="CssSelectorException"/>, and the
/// rule is skipped, as the inliner skips a selector Symfony cannot convert.
/// </summary>
internal sealed class CssSelector
{
    private readonly List<Complex> _alternatives;

    private CssSelector(List<Complex> alternatives) => _alternatives = alternatives;

    public static CssSelector Parse(string selector) => new(new Parser(selector).ParseGroup());

    public bool Matches(LxNode element)
    {
        foreach (var alternative in _alternatives)
        {
            if (alternative.Matches(element))
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------- model

    private sealed class Complex(List<(char Combinator, Compound Compound)> parts)
    {
        /// <summary>Parts left to right; the combinator of the first part is unused.</summary>
        public List<(char Combinator, Compound Compound)> Parts { get; } = parts;

        public bool Matches(LxNode element) => MatchFrom(element, Parts.Count - 1);

        private bool MatchFrom(LxNode element, int index)
        {
            var (combinator, compound) = Parts[index];
            if (!compound.Matches(element))
                return false;
            if (index == 0)
                return true;
            switch (combinator)
            {
                case ' ':
                    for (var ancestor = element.Parent; ancestor is { Kind: LxKind.Element }; ancestor = ancestor.Parent)
                    {
                        if (MatchFrom(ancestor, index - 1))
                            return true;
                    }
                    return false;
                case '>':
                    return element.Parent is { Kind: LxKind.Element } parent && MatchFrom(parent, index - 1);
                case '+':
                    return PreviousElement(element) is { } previous && MatchFrom(previous, index - 1);
                case '~':
                    for (var sibling = PreviousElement(element); sibling is not null; sibling = PreviousElement(sibling))
                    {
                        if (MatchFrom(sibling, index - 1))
                            return true;
                    }
                    return false;
                default:
                    return false;
            }
        }
    }

    private static LxNode? PreviousElement(LxNode element)
    {
        if (element.Parent is null)
            return null;
        var siblings = element.Parent.Children;
        for (var i = siblings.IndexOf(element) - 1; i >= 0; i--)
        {
            if (siblings[i].Kind == LxKind.Element)
                return siblings[i];
        }
        return null;
    }

    private sealed class Compound
    {
        /// <summary>Lower-cased element name, or <c>*</c>.</summary>
        public string Element { get; set; } = "*";

        public List<Func<LxNode, bool>> Conditions { get; } = [];

        public bool Matches(LxNode element)
        {
            if (Element != "*" && element.Name != Element)
                return false;
            foreach (var condition in Conditions)
            {
                if (!condition(element))
                    return false;
            }
            return true;
        }
    }

    // ------------------------------------------------------------------------------------------- tokenizer

    private enum TokenType { Ident, Hash, String, Number, Delimiter, Whitespace, End }

    private readonly record struct Token(TokenType Type, string Value);

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private int _index;

        public Parser(string css) => _tokens = Tokenize(css);

        private Token Peek => _tokens[_index];

        private Token Next() => _tokens[_index++];

        private void SkipWhitespace()
        {
            while (Peek.Type == TokenType.Whitespace)
                _index++;
        }

        private static List<Token> Tokenize(string css)
        {
            var tokens = new List<Token>();
            var i = 0;
            while (i < css.Length)
            {
                var c = css[i];
                if (c is ' ' or '\t' or '\n' or '\r' or '\f')
                {
                    while (i < css.Length && css[i] is ' ' or '\t' or '\n' or '\r' or '\f')
                        i++;
                    tokens.Add(new Token(TokenType.Whitespace, " "));
                    continue;
                }
                if (c == '#' && i + 1 < css.Length && IsNameChar(css[i + 1]))
                {
                    i++;
                    tokens.Add(new Token(TokenType.Hash, ReadName(css, ref i)));
                    continue;
                }
                if (c is '"' or '\'')
                {
                    var end = css.IndexOf(c, i + 1);
                    if (end < 0)
                        throw new CssSelectorException("Unclosed string.");
                    tokens.Add(new Token(TokenType.String, css[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }
                if (IsNameStart(css, i))
                {
                    tokens.Add(new Token(TokenType.Ident, ReadName(css, ref i)));
                    continue;
                }
                if (char.IsAsciiDigit(c))
                {
                    var start = i;
                    while (i < css.Length && (char.IsAsciiDigit(css[i]) || css[i] == '.'))
                        i++;
                    tokens.Add(new Token(TokenType.Number, css[start..i]));
                    continue;
                }
                if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? css.Length : end + 2;
                    continue;
                }
                tokens.Add(new Token(TokenType.Delimiter, c.ToString()));
                i++;
            }
            tokens.Add(new Token(TokenType.End, string.Empty));
            return tokens;
        }

        private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' || c > 0x7F || c == '\\';

        private static bool IsNameStart(string css, int i)
        {
            var c = css[i];
            if (char.IsAsciiLetter(c) || c == '_' || c > 0x7F || c == '\\')
                return true;
            return c == '-' && i + 1 < css.Length && (char.IsAsciiLetter(css[i + 1]) || css[i + 1] is '_' or '-' || css[i + 1] > 0x7F);
        }

        private static string ReadName(string css, ref int i)
        {
            var builder = new StringBuilder();
            while (i < css.Length && IsNameChar(css[i]))
            {
                if (css[i] == '\\')
                {
                    if (i + 1 >= css.Length)
                        throw new CssSelectorException("Invalid escape.");
                    builder.Append(css[i + 1]);
                    i += 2;
                    continue;
                }
                builder.Append(css[i++]);
            }
            return builder.ToString();
        }

        // --------------------------------------------------------------------------------------- parser

        public List<Complex> ParseGroup()
        {
            var result = new List<Complex>();
            SkipWhitespace();
            while (true)
            {
                result.Add(ParseComplex());
                if (Peek.Type == TokenType.Delimiter && Peek.Value == ",")
                {
                    Next();
                    SkipWhitespace();
                    continue;
                }
                if (Peek.Type != TokenType.End)
                    throw new CssSelectorException("Unexpected token " + Peek.Value);
                return result;
            }
        }

        private Complex ParseComplex()
        {
            var parts = new List<(char, Compound)> { (' ', ParseCompound(inNegation: false)) };
            while (true)
            {
                var sawSpace = Peek.Type == TokenType.Whitespace;
                SkipWhitespace();
                if (Peek.Type == TokenType.End || (Peek.Type == TokenType.Delimiter && Peek.Value is "," or ")"))
                    return new Complex(parts);
                var combinator = ' ';
                if (Peek.Type == TokenType.Delimiter && Peek.Value is ">" or "+" or "~")
                {
                    combinator = Next().Value[0];
                    SkipWhitespace();
                }
                else if (!sawSpace)
                {
                    throw new CssSelectorException("Expected selector, got " + Peek.Value);
                }
                parts.Add((combinator, ParseCompound(inNegation: false)));
            }
        }

        private Compound ParseCompound(bool inNegation)
        {
            var compound = new Compound();
            var hasElement = false;
            if (Peek.Type == TokenType.Ident || (Peek.Type == TokenType.Delimiter && Peek.Value == "*"))
            {
                var name = Next().Value;
                if (Peek.Type == TokenType.Delimiter && Peek.Value == "|")
                {
                    Next();
                    name = Peek.Type == TokenType.Ident || Peek.Value == "*" ? Next().Value : throw new CssSelectorException("Expected element name.");
                }
                compound.Element = name == "*" ? "*" : name.ToLowerInvariant();
                hasElement = true;
            }
            var any = hasElement;
            while (true)
            {
                var token = Peek;
                if (token.Type == TokenType.Hash)
                {
                    Next();
                    var id = token.Value;
                    compound.Conditions.Add(e => e.GetAttribute("id") == id);
                }
                else if (token.Type == TokenType.Delimiter && token.Value == ".")
                {
                    Next();
                    if (Peek.Type != TokenType.Ident)
                        throw new CssSelectorException("Expected class name.");
                    var name = Next().Value;
                    compound.Conditions.Add(e => Includes(e.GetAttribute("class"), name));
                }
                else if (token.Type == TokenType.Delimiter && token.Value == "[")
                {
                    Next();
                    compound.Conditions.Add(ParseAttribute());
                }
                else if (token.Type == TokenType.Delimiter && token.Value == ":")
                {
                    Next();
                    if (Peek.Type == TokenType.Delimiter && Peek.Value == ":")
                        throw new CssSelectorException("Pseudo-elements are not supported.");
                    if (Peek.Type != TokenType.Ident)
                        throw new CssSelectorException("Expected pseudo-class name.");
                    var name = Next().Value.ToLowerInvariant();
                    if (name is "first-line" or "first-letter" or "before" or "after")
                        throw new CssSelectorException("Pseudo-elements are not supported.");
                    if (Peek.Type == TokenType.Delimiter && Peek.Value == "(")
                    {
                        Next();
                        SkipWhitespace();
                        if (name == "not")
                        {
                            if (inNegation)
                                throw new CssSelectorException("Got nested :not().");
                            var sub = ParseCompound(inNegation: true);
                            SkipWhitespace();
                            ExpectClose();
                            compound.Conditions.Add(Negation(compound, sub));
                        }
                        else
                        {
                            var arguments = new List<Token>();
                            while (!(Peek.Type == TokenType.Delimiter && Peek.Value == ")"))
                            {
                                if (Peek.Type == TokenType.End)
                                    throw new CssSelectorException("Unclosed function.");
                                var argument = Next();
                                if (argument.Type != TokenType.Whitespace)
                                    arguments.Add(argument);
                            }
                            Next();
                            compound.Conditions.Add(Function(compound, name, arguments));
                        }
                    }
                    else
                    {
                        compound.Conditions.Add(PseudoClass(compound, name));
                    }
                }
                else
                {
                    break;
                }
                any = true;
            }
            if (!any)
                throw new CssSelectorException("Expected selector, got " + Peek.Value);
            return compound;
        }

        private void ExpectClose()
        {
            if (!(Peek.Type == TokenType.Delimiter && Peek.Value == ")"))
                throw new CssSelectorException("Expected ')'.");
            Next();
        }

        private Func<LxNode, bool> ParseAttribute()
        {
            SkipWhitespace();
            if (Peek.Type != TokenType.Ident)
                throw new CssSelectorException("Expected attribute name.");
            var name = Next().Value.ToLowerInvariant();
            SkipWhitespace();
            if (Peek.Type == TokenType.Delimiter && Peek.Value == "]")
            {
                Next();
                return e => HasAttribute(e, name);
            }
            string op;
            if (Peek.Type == TokenType.Delimiter && Peek.Value == "=")
            {
                op = "=";
                Next();
            }
            else if (Peek.Type == TokenType.Delimiter && Peek.Value is "~" or "|" or "^" or "$" or "*" or "!")
            {
                op = Next().Value;
                if (!(Peek.Type == TokenType.Delimiter && Peek.Value == "="))
                    throw new CssSelectorException("Operator expected.");
                Next();
                op += "=";
            }
            else
            {
                throw new CssSelectorException("Operator expected.");
            }
            SkipWhitespace();
            if (Peek.Type is not (TokenType.Ident or TokenType.String or TokenType.Number))
                throw new CssSelectorException("Expected string or identifier.");
            var value = Next().Value;
            SkipWhitespace();
            if (!(Peek.Type == TokenType.Delimiter && Peek.Value == "]"))
                throw new CssSelectorException("Expected ']'.");
            Next();
            return op switch
            {
                "=" => e => HasAttribute(e, name) && (e.GetAttribute(name) ?? string.Empty) == value,
                "~=" => value.Length > 0 && value.IndexOfAny([' ', '\t', '\n', '\r', '\f']) < 0
                    ? e => HasAttribute(e, name) && Includes(e.GetAttribute(name), value)
                    : static _ => false,
                "|=" => e => HasAttribute(e, name) && ((e.GetAttribute(name) ?? string.Empty) == value || (e.GetAttribute(name) ?? string.Empty).StartsWith(value + "-", StringComparison.Ordinal)),
                "^=" => value.Length > 0 ? e => HasAttribute(e, name) && (e.GetAttribute(name) ?? string.Empty).StartsWith(value, StringComparison.Ordinal) : static _ => false,
                "$=" => value.Length > 0 ? e => HasAttribute(e, name) && (e.GetAttribute(name) ?? string.Empty).EndsWith(value, StringComparison.Ordinal) : static _ => false,
                "*=" => value.Length > 0 ? e => HasAttribute(e, name) && (e.GetAttribute(name) ?? string.Empty).Contains(value, StringComparison.Ordinal) : static _ => false,
                _ => value.Length > 0
                    ? e => !HasAttribute(e, name) || e.GetAttribute(name) != value
                    : e => HasAttribute(e, name) && (e.GetAttribute(name) ?? string.Empty) != value,
            };
        }
    }

    // ------------------------------------------------------------------------------------------- translation

    private static bool HasAttribute(LxNode element, string name)
    {
        var attrs = element.Attributes;
        for (var i = 0; i < attrs.Count; i++)
        {
            if (attrs[i].Name == name)
                return true;
        }
        return false;
    }

    /// <summary>XPath's <c>contains(concat(' ', normalize-space(@a), ' '), ' v ')</c>.</summary>
    private static bool Includes(string? attribute, string value)
    {
        if (attribute is null || value.Length == 0)
            return false;
        var span = attribute.AsSpan();
        var val = value.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && span[i] is ' ' or '\t' or '\n' or '\r')
                i++;
            var start = i;
            while (i < span.Length && span[i] is not (' ' or '\t' or '\n' or '\r'))
                i++;
            if (i - start == val.Length && span.Slice(start, val.Length).SequenceEqual(val))
                return true;
        }
        return false;
    }

    private static List<LxNode> ElementSiblings(LxNode element)
        => element.Parent is { } parent ? parent.Elements().ToList() : [element];

    private static bool HasElementParent(LxNode element) => element.Parent is { Kind: LxKind.Element };

    private static string TypeOf(Compound compound, string pseudo)
        => compound.Element == "*" ? throw new CssSelectorException($"\"*:{pseudo}\" is not implemented.") : compound.Element;

    private static Func<LxNode, bool> PseudoClass(Compound compound, string name)
    {
        switch (name)
        {
            case "root":
                return static e => !HasElementParent(e);
            case "scope":
                return static _ => true;
            case "first-child":
                return static e => HasElementParent(e) && ElementSiblings(e)[0] == e;
            case "last-child":
                return static e => HasElementParent(e) && ElementSiblings(e)[^1] == e;
            case "only-child":
                return static e => HasElementParent(e) && ElementSiblings(e).Count == 1;
            case "first-of-type":
                {
                    var type = TypeOf(compound, name);
                    return e => HasElementParent(e) && ElementSiblings(e).First(s => s.Name == type) == e;
                }
            case "last-of-type":
                {
                    var type = TypeOf(compound, name);
                    return e => HasElementParent(e) && ElementSiblings(e).Last(s => s.Name == type) == e;
                }
            case "only-of-type":
                {
                    var type = TypeOf(compound, name);
                    return e => ElementSiblings(e).Count(s => s.Name == type) == 1;
                }
            case "empty":
                return static e => !e.Children.Any(static c => c.Kind == LxKind.Element || (c.Kind is LxKind.Text or LxKind.Preserve && c.Content!.Length > 0));
            case "checked":
                return static e => (HasAttribute(e, "selected") && e.Name == "option")
                    || (HasAttribute(e, "checked") && e.Name is "input" or "command" && e.GetAttribute("type") is "checkbox" or "radio");
            case "link":
                return static e => HasAttribute(e, "href") && e.Name is "a" or "link" or "area";
            case "selected":
                return static e => HasAttribute(e, "selected") && e.Name == "option";
            case "invalid" or "hover" or "visited":
                return static _ => false;
            case "disabled":
                return static e => (HasAttribute(e, "disabled") && (IsField(e) || e.Name is "command" or "optgroup" or "option"))
                    || (IsField(e) && InDisablingFieldset(e));
            case "enabled":
                return static e => (HasAttribute(e, "href") && e.Name is "a" or "link" or "area")
                    || (e.Name is "command" or "optgroup" && !HasAttribute(e, "disabled"))
                    || ((IsField(e) || e.Name == "keygen") && !(HasAttribute(e, "disabled") || InDisablingFieldset(e)))
                    || (e.Name == "option" && !(HasAttribute(e, "disabled") || Ancestors(e).Any(a => a.Name == "optgroup" && HasAttribute(a, "disabled"))));
            default:
                throw new CssSelectorException($"The pseudo-class \":{name}\" is not supported.");
        }
    }

    private static bool IsField(LxNode e)
        => (e.Name == "input" && e.GetAttribute("type") is { } type && type != "hidden")
            || e.Name is "button" or "select" or "textarea" or "fieldset";

    private static IEnumerable<LxNode> Ancestors(LxNode e)
    {
        for (var a = e.Parent; a is { Kind: LxKind.Element }; a = a.Parent)
            yield return a;
    }

    /// <summary>Symfony's <c>DISABLING_FIELDSET</c>: inside a disabled fieldset, outside its first legend.</summary>
    private static bool InDisablingFieldset(LxNode e)
    {
        foreach (var fieldset in Ancestors(e).Where(a => a.Name == "fieldset" && HasAttribute(a, "disabled")))
        {
            var legend = fieldset.Elements().FirstOrDefault(c => c.Name == "legend");
            if (legend is null || !Ancestors(e).Contains(legend))
                return true;
        }
        return false;
    }

    private static Func<LxNode, bool> Negation(Compound outer, Compound sub)
    {
        // :not(*) has no condition: Symfony writes "0", which matches nothing.
        if (sub.Element == "*" && sub.Conditions.Count == 0)
            return static _ => false;
        _ = outer;
        return e => !sub.Matches(e);
    }

    private static Func<LxNode, bool> Function(Compound compound, string name, List<Token> arguments)
    {
        switch (name)
        {
            case "nth-child":
            case "nth-last-child":
            case "nth-of-type":
            case "nth-last-of-type":
                {
                    var (a, b) = ParseSeries(arguments);
                    var last = name.Contains("last", StringComparison.Ordinal);
                    string? type = name.EndsWith("of-type", StringComparison.Ordinal) ? TypeOf(compound, name + "()") : null;
                    return e =>
                    {
                        if (!HasElementParent(e))
                            return false;
                        var siblings = ElementSiblings(e).Where(s => type is null || s.Name == type).ToList();
                        var index = siblings.IndexOf(e);
                        if (index < 0)
                            return false;
                        var position = last ? siblings.Count - index : index + 1;
                        if (a == 0)
                            return position == b;
                        var n = position - b;
                        return n % a == 0 && n / a >= 0;
                    };
                }
            case "contains":
                {
                    if (arguments.Count != 1 || arguments[0].Type is not (TokenType.String or TokenType.Ident))
                        throw new CssSelectorException("Expected a single string or identifier for :contains().");
                    var value = arguments[0].Value;
                    return e => TextOf(e).Contains(value, StringComparison.Ordinal);
                }
            case "lang":
                {
                    if (arguments.Count != 1 || arguments[0].Type is not (TokenType.String or TokenType.Ident))
                        throw new CssSelectorException("Expected a single string or identifier for :lang().");
                    var value = arguments[0].Value.ToLowerInvariant() + "-";
                    return e =>
                    {
                        for (var node = e; node is { Kind: LxKind.Element }; node = node.Parent)
                        {
                            if (node.GetAttribute("lang") is { } lang)
                                return (lang.ToLowerInvariant() + "-").StartsWith(value, StringComparison.Ordinal);
                            if (HasAttribute(node, "lang"))
                                return value == "-";
                        }
                        return false;
                    };
                }
            default:
                throw new CssSelectorException($"The function \":{name}()\" is not supported.");
        }
    }

    private static string TextOf(LxNode node)
    {
        var builder = new StringBuilder();
        void Walk(LxNode n)
        {
            foreach (var child in n.Children)
            {
                if (child.Kind is LxKind.Text or LxKind.Preserve)
                    builder.Append(child.Content);
                else if (child.Kind == LxKind.Element)
                    Walk(child);
            }
        }
        Walk(node);
        return builder.ToString();
    }

    /// <summary>Symfony's <c>Parser::parseSeries</c>.</summary>
    private static (int A, int B) ParseSeries(List<Token> tokens)
    {
        var joined = string.Concat(tokens.Select(t => t.Value)).Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (joined == "odd")
            return (2, 1);
        if (joined == "even")
            return (2, 0);
        if (joined == "n")
            return (1, 0);
        if (!joined.Contains('n'))
            return (0, ParseInt(joined));
        var parts = joined.Split('n', 2);
        var first = parts[0];
        var a = first switch
        {
            "" or "+" => 1,
            "-" => -1,
            _ => ParseInt(first),
        };
        var b = parts[1].Length == 0 ? 0 : ParseInt(parts[1]);
        return (a, b);
    }

    private static int ParseInt(string value)
        => int.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var result)
            ? result
            : throw new CssSelectorException($"Invalid series: \"{value}\".");
}
