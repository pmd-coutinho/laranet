using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Views;

/// <summary>One line of a translation file: its full key (<c>messages.welcome</c>, or the sentence of a <c>lang/en.json</c>
/// line) and its text, or null for a group of lines (<c>messages</c>, <c>validation.between</c>).</summary>
internal readonly record struct TranslationEntry(string Key, string? Line);

/// <summary>
/// One translation file (M14), read by the generator for the build-time checks: <c>lang/{locale}.json</c> (sentence
/// keys) or <c>lang/{locale}/{group}.json</c>. <c>lang/vendor/...</c> files (package namespaces) are not read; a key
/// with a namespace (<c>laranet::dates.ago</c>) is not checked.
/// </summary>
internal sealed record TranslationFile(
    string Path,
    string Locale,
    bool Sentences,
    EquatableArray<TranslationEntry> Entries,
    string? Error = null,
    int ErrorStart = 0,
    LinePositionSpan ErrorLines = default)
{
    /// <summary>The file at <paramref name="path"/>, or null when it is not a translation file of the lang folder.</summary>
    public static TranslationFile? Create(string path, string text, string langRoot)
    {
        if (!TryClassify(path, langRoot, out var locale, out var group))
            return null;
        try
        {
            var root = MiniJson.Parse(text);
            if (root is not Dictionary<string, object?> lines)
                return Failed(path, locale, group is null, text, 0, "the top level must be an object of lines");
            var entries = new List<TranslationEntry>();
            if (group is null)
            {
                foreach (var pair in lines)
                {
                    if (pair.Value is string line)
                        entries.Add(new TranslationEntry(pair.Key, line));
                }
            }
            else
            {
                entries.Add(new TranslationEntry(group, null));
                Flatten(group, lines, entries);
            }
            return new TranslationFile(path, locale, group is null, entries.ToEquatableArray());
        }
        catch (MiniJson.JsonError error)
        {
            return Failed(path, locale, group is null, text, error.Position, error.Message);
        }
    }

    private static TranslationFile Failed(string path, string locale, bool sentences, string text, int position, string message)
    {
        var source = SourceText.From(text);
        position = Math.Max(0, Math.Min(position, text.Length));
        var at = source.Lines.GetLinePosition(position);
        return new TranslationFile(path, locale, sentences, EquatableArray<TranslationEntry>.Empty, message, position, new LinePositionSpan(at, at));
    }

    // As the run time's catalog (Laravel's Arr::get): a key with a dot is found only at the top level of a group,
    // as an exact key, and its value is not walked; below the top level such a key cannot be reached. An empty
    // group is a missing key (getLine returns a group only when it has lines).
    private static void Flatten(string prefix, Dictionary<string, object?> lines, List<TranslationEntry> entries, bool topLevel = true)
    {
        foreach (var pair in lines)
        {
            if (pair.Key.IndexOf('.') < 0)
                Add(prefix + "." + pair.Key, pair.Value, entries);
        }
        if (!topLevel)
            return;
        foreach (var pair in lines)
        {
            if (pair.Key.IndexOf('.') >= 0)
                Add(prefix + "." + pair.Key, pair.Value, entries, walk: false);
        }
    }

    private static void Add(string key, object? value, List<TranslationEntry> entries, bool walk = true)
    {
        switch (value)
        {
            case string line:
                entries.Add(new TranslationEntry(key, line));
                break;
            case Dictionary<string, object?> group when group.Count > 0:
                entries.Add(new TranslationEntry(key, null));
                if (walk)
                    Flatten(key, group, entries, topLevel: false);
                break;
            case List<object?> list when list.Count > 0:
                // As at run time (and in PHP), an array's items have the keys 0, 1, ...
                entries.Add(new TranslationEntry(key, null));
                if (walk)
                {
                    for (var i = 0; i < list.Count; i++)
                        Add(key + "." + i.ToString(CultureInfo.InvariantCulture), list[i], entries);
                }
                break;
        }
    }

    /// <summary>
    /// <c>{root}/en.json</c> is the locale's sentence lines; <c>{root}/en/messages.json</c> the group <c>messages</c>,
    /// and <c>{root}/en/admin/users.json</c> the group <c>admin/users</c>. Without a root (a project that does not
    /// import the LaraNet targets) the last <c>/lang/</c> folder of the path is the root.
    /// </summary>
    internal static bool TryClassify(string path, string langRoot, out string locale, out string? group)
    {
        locale = string.Empty;
        group = null;
        var normalized = path.Replace('\\', '/');
        if (!normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;
        string relative;
        var root = langRoot.Replace('\\', '/');
        if (root.Length > 0)
        {
            if (!root.EndsWith("/", StringComparison.Ordinal))
                root += "/";
            if (!normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return false;
            relative = normalized.Substring(root.Length);
        }
        else
        {
            var index = normalized.LastIndexOf("/lang/", StringComparison.Ordinal);
            if (index < 0)
                return false;
            relative = normalized.Substring(index + "/lang/".Length);
        }
        relative = relative.Substring(0, relative.Length - ".json".Length);
        var parts = relative.Split('/');
        if (parts.Length == 0 || parts.Any(static p => p.Length == 0) || parts[0] == "vendor")
            return false;
        locale = parts[0];
        if (parts.Length > 1)
            group = string.Join("/", parts, 1, parts.Length - 1);
        return true;
    }
}

/// <summary>
/// Every translation file of the project, and the fallback locale, which a literal key must have a line in (LN111).
/// Compared by value; the lookup index is built on first use and is not part of the comparison.
/// </summary>
internal sealed class TranslationSet : IEquatable<TranslationSet>
{
    private Dictionary<string, Dictionary<string, string?>>? _index;

    public TranslationSet(string fallback, EquatableArray<TranslationFile> files)
    {
        Fallback = fallback;
        Files = files;
    }

    public string Fallback { get; }

    public EquatableArray<TranslationFile> Files { get; }

    /// <summary>The locales other than the fallback that have at least one file, in order.</summary>
    public IEnumerable<string> OtherLocales => Files.Select(static f => f.Locale).Where(l => l != Fallback).Distinct().OrderBy(static l => l, StringComparer.Ordinal);

    /// <summary>
    /// The line of <paramref name="key"/> in <paramref name="locale"/> as the translator finds it: the sentence line
    /// first, then the group line. Found with a null line for a group of lines.
    /// </summary>
    public bool TryGet(string locale, string key, out string? line)
    {
        line = null;
        return Index.TryGetValue(locale, out var lines) && lines.TryGetValue(key, out line);
    }

    /// <summary>
    /// The keys of the lines (not groups) in <paramref name="groups"/> of <paramref name="locale"/>'s group files, in
    /// ordinal order: the keys an Inertia page can look up in the lines the server shares (M14).
    /// </summary>
    public IEnumerable<string> LineKeys(string locale, IEnumerable<string> groups)
    {
        var prefixes = groups.Select(static g => g + ".").ToArray();
        var lines = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (locale == "en")
        {
            foreach (var entry in FrameworkLines.Entries)
                lines[entry.Key] = entry.Line;
        }
        foreach (var file in Files.Where(f => !f.Sentences && f.Locale == locale))
        {
            foreach (var entry in file.Entries)
                lines[entry.Key] = entry.Line;
        }
        return lines.Where(pair => pair.Value is not null && prefixes.Any(p => pair.Key.StartsWith(p, StringComparison.Ordinal)))
            .Select(static pair => pair.Key)
            .OrderBy(static k => k, StringComparer.Ordinal);
    }

    private Dictionary<string, Dictionary<string, string?>> Index => _index ??= BuildIndex();

    private Dictionary<string, Dictionary<string, string?>> BuildIndex()
    {
        var index = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);
        Dictionary<string, string?> For(string locale)
        {
            if (!index.TryGetValue(locale, out var lines))
                index[locale] = lines = new Dictionary<string, string?>(StringComparer.Ordinal);
            return lines;
        }
        // LaraNet ships Laravel's English validation, auth, pagination and passwords lines; the app's own lines win.
        var en = For("en");
        foreach (var entry in FrameworkLines.Entries)
            en[entry.Key] = entry.Line;
        foreach (var file in Files.Where(static f => !f.Sentences))
        {
            var lines = For(file.Locale);
            foreach (var entry in file.Entries)
                lines[entry.Key] = entry.Line;
        }
        // A sentence line (lang/en.json) is looked up before the groups.
        // (At run time an empty sentence line falls back to the key; the key is still known, so it is not LN111.)
        foreach (var file in Files.Where(static f => f.Sentences))
        {
            var lines = For(file.Locale);
            foreach (var entry in file.Entries)
                lines[entry.Key] = entry.Line;
        }
        return index;
    }

    public bool Equals(TranslationSet? other) =>
        other is not null && Fallback == other.Fallback && Files.Equals(other.Files);

    public override bool Equals(object? obj) => Equals(obj as TranslationSet);

    public override int GetHashCode() => unchecked(Fallback.GetHashCode() * 31 + Files.GetHashCode());
}

/// <summary>The framework's English lines, embedded from <c>LaraNet.Core/Localization/lang/en</c>.</summary>
internal static class FrameworkLines
{
    private static TranslationEntry[]? s_entries;

    public static TranslationEntry[] Entries => s_entries ??= Load();

    private static TranslationEntry[] Load()
    {
        var assembly = typeof(FrameworkLines).Assembly;
        var entries = new List<TranslationEntry>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            const string prefix = "laranet/framework/lang/en/";
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
                continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var file = TranslationFile.Create("/lang/en/" + name.Substring(prefix.Length), reader.ReadToEnd(), string.Empty);
            if (file is not null)
                entries.AddRange(file.Entries);
        }
        return entries.ToArray();
    }
}

/// <summary>The <c>:name</c> placeholders of a line, as Laravel's translator replaces them.</summary>
internal static class Placeholders
{
    // Laravel replaces ":name", ":Name" and ":NAME" for the replacement "name". A colon inside a word ("a:b") or
    // before a digit ("10:30") is not a placeholder anyone writes.
    private static readonly Regex Pattern = new(@"(?<![A-Za-z0-9_]):([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant);

    public static List<string> In(string line)
    {
        var names = new List<string>();
        foreach (Match match in Pattern.Matches(line))
        {
            var name = match.Groups[1].Value;
            if (!names.Contains(name))
                names.Add(name);
        }
        return names;
    }

    /// <summary>Whether the replacement <paramref name="name"/> fills the placeholder <paramref name="placeholder"/>.</summary>
    public static bool Fills(string name, string placeholder) =>
        placeholder == name ||
        (name.Length > 0 && placeholder == char.ToUpperInvariant(name[0]) + name.Substring(1)) ||
        placeholder == name.ToUpperInvariant();

    /// <summary>The placeholders, lowercased, so two locales' lines can be compared.</summary>
    public static string Normalized(string line) =>
        string.Join(",", In(line).Select(static p => p.ToLowerInvariant()).Distinct().OrderBy(static p => p, StringComparer.Ordinal));
}

/// <summary>
/// A small JSON reader for translation files (the generator targets netstandard2.0, where System.Text.Json is not
/// available to analyzers). Objects become dictionaries in file order, arrays lists, strings strings; numbers,
/// booleans and null are read and dropped as null, as the run-time loader skips them.
/// </summary>
internal static class MiniJson
{
    internal sealed class JsonError(string message, int position) : Exception(message)
    {
        public int Position { get; } = position;
    }

    public static object? Parse(string text)
    {
        var i = 0;
        if (text.Length > 0 && text[0] == '﻿')
            i = 1;
        var value = ReadValue(text, ref i, 0);
        SkipWhitespace(text, ref i);
        if (i < text.Length)
            throw new JsonError("unexpected text after the top-level value", i);
        return value;
    }

    private static object? ReadValue(string text, ref int i, int depth)
    {
        if (depth > 64)
            throw new JsonError("the lines are nested too deeply", i);
        SkipWhitespace(text, ref i);
        if (i >= text.Length)
            throw new JsonError("unexpected end of the file", i);
        switch (text[i])
        {
            case '{':
                return ReadObject(text, ref i, depth);
            case '[':
                return ReadArray(text, ref i, depth);
            case '"':
                return ReadString(text, ref i);
            case 't':
                Expect(text, ref i, "true");
                return null;
            case 'f':
                Expect(text, ref i, "false");
                return null;
            case 'n':
                Expect(text, ref i, "null");
                return null;
            default:
                if (text[i] == '-' || char.IsDigit(text[i]))
                {
                    ReadNumber(text, ref i);
                    return null;
                }
                throw new JsonError($"unexpected character '{text[i]}'", i);
        }
    }

    private static Dictionary<string, object?> ReadObject(string text, ref int i, int depth)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        i++;
        SkipWhitespace(text, ref i);
        if (i < text.Length && text[i] == '}')
        {
            i++;
            return result;
        }
        while (true)
        {
            SkipWhitespace(text, ref i);
            if (i >= text.Length || text[i] != '"')
                throw new JsonError("expected a quoted key", i);
            var key = ReadString(text, ref i);
            SkipWhitespace(text, ref i);
            if (i >= text.Length || text[i] != ':')
                throw new JsonError("expected ':' after a key", i);
            i++;
            // As in PHP's json_decode, a repeated key keeps the last value.
            result[key] = ReadValue(text, ref i, depth + 1);
            SkipWhitespace(text, ref i);
            if (i < text.Length && text[i] == ',')
            {
                i++;
                continue;
            }
            if (i < text.Length && text[i] == '}')
            {
                i++;
                return result;
            }
            throw new JsonError("expected ',' or '}'", i);
        }
    }

    private static List<object?> ReadArray(string text, ref int i, int depth)
    {
        var result = new List<object?>();
        i++;
        SkipWhitespace(text, ref i);
        if (i < text.Length && text[i] == ']')
        {
            i++;
            return result;
        }
        while (true)
        {
            result.Add(ReadValue(text, ref i, depth + 1));
            SkipWhitespace(text, ref i);
            if (i < text.Length && text[i] == ',')
            {
                i++;
                continue;
            }
            if (i < text.Length && text[i] == ']')
            {
                i++;
                return result;
            }
            throw new JsonError("expected ',' or ']'", i);
        }
    }

    private static string ReadString(string text, ref int i)
    {
        var start = i;
        i++;
        var builder = new StringBuilder();
        while (i < text.Length)
        {
            var c = text[i++];
            if (c == '"')
                return builder.ToString();
            if (c < ' ')
                throw new JsonError("a control character must be escaped in a string", i - 1);
            if (c != '\\')
            {
                builder.Append(c);
                continue;
            }
            if (i >= text.Length)
                break;
            var escape = text[i++];
            switch (escape)
            {
                case '"': builder.Append('"'); break;
                case '\\': builder.Append('\\'); break;
                case '/': builder.Append('/'); break;
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'u':
                    if (i + 4 > text.Length || !int.TryParse(text.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                        throw new JsonError("invalid \\u escape", i - 2);
                    builder.Append((char)code);
                    i += 4;
                    break;
                default:
                    throw new JsonError($"invalid escape '\\{escape}'", i - 2);
            }
        }
        throw new JsonError("unterminated string", start);
    }

    private static void ReadNumber(string text, ref int i)
    {
        var start = i;
        if (text[i] == '-')
            i++;
        var digits = 0;
        while (i < text.Length && (char.IsDigit(text[i]) || text[i] is '.' or 'e' or 'E' or '+' or '-'))
        {
            i++;
            digits++;
        }
        if (digits == 0 || !double.TryParse(text.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            throw new JsonError("invalid number", start);
    }

    private static void Expect(string text, ref int i, string word)
    {
        if (string.CompareOrdinal(text, i, word, 0, word.Length) != 0)
            throw new JsonError($"unexpected character '{text[i]}'", i);
        i += word.Length;
    }

    private static void SkipWhitespace(string text, ref int i)
    {
        while (i < text.Length && text[i] is ' ' or '\t' or '\r' or '\n')
            i++;
    }
}
