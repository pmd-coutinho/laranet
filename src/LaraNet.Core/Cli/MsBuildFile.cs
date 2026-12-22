using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace LaraNet.Core.Cli;

/// <summary>
/// A small reader for the one fact the CLI needs from a project file or <c>Directory.Build.props</c>: the text of its
/// <c>&lt;RootNamespace&gt;</c>. It checks that the file is well-formed (tags nest and close, comments and quotes end), and
/// does not pull System.Xml into every application.
/// </summary>
internal static class MsBuildFile
{
    /// <summary>
    /// Reads <c>Project/PropertyGroup/RootNamespace</c>; the last one wins, as in MSBuild. <paramref name="value"/> is null when
    /// there is none. Returns false, with <paramref name="problem"/>, for malformed XML, a root element that is not
    /// <c>Project</c>, or a <c>RootNamespace</c> under a <c>Condition</c> (LaraNet cannot evaluate it).
    /// </summary>
    public static bool TryReadRootNamespace(string text, out string? value, [NotNullWhen(false)] out string? problem)
    {
        value = null;
        var stack = new List<string>();
        var conditional = new List<bool>();
        StringBuilder? content = null;
        var sawRoot = false;
        var i = text.Length > 0 && text[0] == '﻿' ? 1 : 0;
        while (i < text.Length)
        {
            if (text[i] != '<')
            {
                var next = text.IndexOf('<', i);
                var end = next < 0 ? text.Length : next;
                if (stack.Count == 0)
                {
                    if (!text.AsSpan(i, end - i).IsWhiteSpace())
                    {
                        problem = "text outside the root element";
                        return false;
                    }
                }
                else
                    content?.Append(text, i, end - i);
                i = end;
                continue;
            }
            if (string.CompareOrdinal(text, i, "<!--", 0, 4) == 0)
            {
                var end = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (end < 0)
                {
                    problem = "a comment is not closed";
                    return false;
                }
                i = end + 3;
            }
            else if (string.CompareOrdinal(text, i, "<![CDATA[", 0, 9) == 0)
            {
                var end = text.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                if (end < 0 || stack.Count == 0)
                {
                    problem = "a CDATA section is not closed or is outside the root element";
                    return false;
                }
                content?.Append(text, i + 9, end - i - 9);
                i = end + 3;
            }
            else if (string.CompareOrdinal(text, i, "<?", 0, 2) == 0)
            {
                var end = text.IndexOf("?>", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    problem = "a processing instruction is not closed";
                    return false;
                }
                i = end + 2;
            }
            else if (string.CompareOrdinal(text, i, "<!", 0, 2) == 0)
            {
                problem = "a DTD or DOCTYPE declaration, which project files do not have";
                return false;
            }
            else if (i + 1 < text.Length && text[i + 1] == '/')
            {
                var end = text.IndexOf('>', i);
                if (end < 0)
                {
                    problem = "a closing tag is not finished";
                    return false;
                }
                var name = text.AsSpan(i + 2, end - i - 2).Trim().ToString();
                if (stack.Count == 0 || stack[^1] != name)
                {
                    problem = $"</{name}> does not close {(stack.Count == 0 ? "an open element" : "<" + stack[^1] + ">")}";
                    return false;
                }
                if (stack.Count == 3 && name == "RootNamespace" && stack[1] == "PropertyGroup" && content is not null)
                    value = content.ToString();
                if (stack.Count == 3)
                    content = null;
                stack.RemoveAt(stack.Count - 1);
                conditional.RemoveAt(conditional.Count - 1);
                i = end + 1;
            }
            else
            {
                if (!TryReadTag(text, i, out var name, out var hasCondition, out var selfClosing, out var tagEnd, out problem))
                    return false;
                if (stack.Count == 0)
                {
                    if (sawRoot)
                    {
                        problem = "more than one root element";
                        return false;
                    }
                    if (name != "Project")
                    {
                        problem = $"the root element is <{name}>, not <Project>";
                        return false;
                    }
                    sawRoot = true;
                }
                stack.Add(name);
                conditional.Add(hasCondition);
                if (stack.Count == 3 && name == "RootNamespace" && stack[1] == "PropertyGroup")
                {
                    if (conditional[1] || hasCondition)
                    {
                        problem = "<RootNamespace> depends on a Condition, which LaraNet cannot evaluate; set it without a Condition";
                        return false;
                    }
                    content = new StringBuilder();
                    // A later <RootNamespace/> clears an earlier value, as in MSBuild.
                    value = "";
                }
                if (selfClosing)
                {
                    stack.RemoveAt(stack.Count - 1);
                    conditional.RemoveAt(conditional.Count - 1);
                    if (content is not null && stack.Count == 2)
                        content = null;
                }
                i = tagEnd;
            }
        }
        if (stack.Count > 0)
        {
            problem = $"<{stack[^1]}> is not closed";
            return false;
        }
        if (!sawRoot)
        {
            problem = "there is no root element";
            return false;
        }
        problem = null;
        return true;
    }

    private static bool TryReadTag(string text, int start, out string name, out bool hasCondition, out bool selfClosing, out int tagEnd, [NotNullWhen(false)] out string? problem)
    {
        name = "";
        hasCondition = false;
        selfClosing = false;
        tagEnd = start;
        var i = start + 1;
        var nameStart = i;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '>' && text[i] != '/')
            i++;
        name = text[nameStart..i];
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            problem = "a tag has no valid name";
            return false;
        }
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '>')
            {
                tagEnd = i + 1;
                problem = null;
                return true;
            }
            if (c == '/')
            {
                if (i + 1 < text.Length && text[i + 1] == '>')
                {
                    selfClosing = true;
                    tagEnd = i + 2;
                    problem = null;
                    return true;
                }
                problem = $"<{name}> has a stray '/'";
                return false;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            var attributeStart = i;
            while (i < text.Length && text[i] != '=' && !char.IsWhiteSpace(text[i]) && text[i] != '>' && text[i] != '/')
                i++;
            var attribute = text[attributeStart..i];
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (attribute.Length == 0 || i >= text.Length || text[i] != '=')
            {
                problem = $"<{name}> has an attribute without a value";
                return false;
            }
            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length || (text[i] != '"' && text[i] != '\''))
            {
                problem = $"an attribute of <{name}> is not quoted";
                return false;
            }
            var quote = text[i];
            var close = text.IndexOf(quote, i + 1);
            if (close < 0)
            {
                problem = $"an attribute of <{name}> is not closed";
                return false;
            }
            if (attribute == "Condition")
                hasCondition = true;
            i = close + 1;
        }
        problem = $"<{name}> is not finished";
        return false;
    }
}
