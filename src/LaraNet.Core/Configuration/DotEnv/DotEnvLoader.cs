using System.Text;

namespace LaraNet.Core.Configuration.DotEnv;

/// <summary>
/// Loads parsed entries into an <see cref="IEnvironmentStore"/> with phpdotenv's immutable writer, as Laravel does:
/// a variable already set outside this load (a real environment variable, even an empty one) is never overwritten or
/// cleared, while a later line of the same load overrides an earlier one. Each value's <c>${VAR}</c> references are
/// resolved against the store as it stands when the line is reached (phpdotenv's <c>Resolver</c>, nesting included).
/// </summary>
internal sealed class DotEnvLoader
{
    private readonly IEnvironmentStore _store;
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);

    /// <summary>A loader that writes to <paramref name="store"/>.</summary>
    public DotEnvLoader(IEnvironmentStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>
    /// Loads <paramref name="entries"/> and returns the variables this load set (null for one it cleared), as
    /// phpdotenv's <c>load()</c> returns them.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Load(IEnumerable<DotEnvEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var vars = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Value is { } value)
            {
                var resolved = Resolve(value);
                if (Write(entry.Name, resolved))
                    vars[entry.Name] = resolved;
            }
            else if (Delete(entry.Name))
            {
                vars[entry.Name] = null;
            }
        }
        return vars;
    }

    private bool IsExternallyDefined(string name) => _store.Get(name) is not null && !_loaded.Contains(name);

    private bool Write(string name, string value)
    {
        if (IsExternallyDefined(name) || !_store.Set(name, value))
            return false;
        _loaded.Add(name);
        return true;
    }

    private bool Delete(string name)
    {
        if (IsExternallyDefined(name) || !_store.Clear(name))
            return false;
        _loaded.Remove(name);
        return true;
    }

    private const string NameChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.";

    /// <summary>phpdotenv 5.8's <c>Resolver::resolve</c>: replaces <c>${NAME}</c> references, innermost first.</summary>
    internal string Resolve(DotEnvValue value)
    {
        var chars = value.Chars;
        var vars = value.Vars;
        if (vars.Length == 0)
            return Encoding.UTF8.GetString(chars);

        var tail = new List<byte[]>();
        var used = new List<int>();
        var cut = chars.Length;
        foreach (var i in Offsets(chars, vars))
        {
            var head = new List<byte>(chars.AsSpan(i, cut - i).ToArray());
            cut = i;
            // A variable can run on into the text resolved after it.
            var need = Needed(head);
            while (need is not null && tail.Count > 0)
            {
                var top = tail.Count - 1;
                var piece = tail[top];
                var from = used[top];
                var to = need.Length == 0 ? from + Strspn(piece, from) : from;
                if (to < piece.Length)
                {
                    need = need.Length != 0 && piece[to] == need[0] ? need[1..] : null;
                    to++;
                }
                head.AddRange(piece.AsSpan(from, to - from).ToArray());
                if (to < piece.Length)
                {
                    used[top] = to;
                }
                else
                {
                    tail.RemoveAt(top);
                    used.RemoveAt(top);
                }
            }
            var resolved = ResolveVariable(head.ToArray());
            if (resolved.Length != 0)
            {
                tail.Add(resolved);
                used.Add(0);
            }
        }
        var result = new List<byte>(chars.AsSpan(0, cut).ToArray());
        for (var top = tail.Count - 1; top >= 0; top--)
            result.AddRange(tail[top].AsSpan(used[top]).ToArray());
        return Encoding.UTF8.GetString(result.ToArray());
    }

    private static int Strspn(byte[] piece, int from)
    {
        var count = 0;
        while (from + count < piece.Length && NameChars.Contains((char)piece[from + count], StringComparison.Ordinal) && piece[from + count] < 0x80)
            count++;
        return count;
    }

    // Byte offsets of the character offsets in vars (largest first), returned largest first.
    private static List<int> Offsets(byte[] chars, int[] vars)
    {
        var offsets = new List<int>(vars.Length);
        var character = 0;
        var b = 0;
        for (var v = vars.Length - 1; v >= 0; v--)
        {
            b = SkipChars(chars, b, vars[v] - character);
            character = vars[v];
            offsets.Add(b);
        }
        offsets.Reverse();
        return offsets;
    }

    // Moves forward count characters: every byte that is not a continuation byte starts one.
    private static int SkipChars(byte[] chars, int b, int count)
    {
        var seen = 0;
        while (b < chars.Length)
        {
            if ((chars[b] & 0xC0) != 0x80)
            {
                if (seen == count)
                    return b;
                seen++;
            }
            b++;
        }
        return b;
    }

    private static byte[]? Needed(List<byte> head)
    {
        if (head.Count == 0)
            return "${"u8.ToArray();
        if (head.Count == 1 && head[0] == '$')
            return "{"u8.ToArray();
        if (head.Count >= 2 && head[0] == '$' && head[1] == '{')
        {
            var span = 0;
            while (2 + span < head.Count && head[2 + span] < 0x80 && NameChars.Contains((char)head[2 + span], StringComparison.Ordinal))
                span++;
            if (span == head.Count - 2)
                return [];
        }
        return null;
    }

    // /\A\${([a-zA-Z0-9_.]+)}/ replaced once with the variable's value, when it has one.
    private byte[] ResolveVariable(byte[] str)
    {
        if (str.Length < 4 || str[0] != '$' || str[1] != '{')
            return str;
        var end = 2;
        while (end < str.Length && str[end] < 0x80 && NameChars.Contains((char)str[end], StringComparison.Ordinal))
            end++;
        if (end == 2 || end >= str.Length || str[end] != '}')
            return str;
        var name = Encoding.ASCII.GetString(str, 2, end - 2);
        var value = _store.Get(name);
        if (value is null)
            return str;
        return [.. Encoding.UTF8.GetBytes(value), .. str.AsSpan(end + 1)];
    }
}
