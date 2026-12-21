using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LaraNet.Core.Diagnostics;

namespace LaraNet.Telescope.Recording;

/// <summary>
/// Scrubs sensitive data from Telescope entries <b>before</b> they enter the recording buffer or storage.
/// Covers hidden request/response parameters, hidden headers, cookies, session values, secret SQL bindings,
/// <c>APP_KEY</c>, connection strings, Bearer tokens, and payload size truncation.
/// </summary>
public sealed partial class TelescopeScrubber
{
    public const string Mask = "********";

    private static readonly string[] SecretColumnFragments =
    [
        "password", "passwd", "pwd", "secret", "token", "api_key", "apikey",
        "private_key", "privatekey", "credential", "authorization", "cookie",
        "session", "app_key", "salt", "client_secret",
    ];

    private readonly TelescopeOptions _options;

    public TelescopeScrubber(TelescopeOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Scrubs an entry's content and tags in place prior to buffering.</summary>
    public void ScrubEntry(IncomingEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ScrubNode(entry.Content, depth: 0);
        for (var i = 0; i < entry.Tags.Count; i++)
            entry.Tags[i] = ScrubString(entry.Tags[i]);
    }

    /// <summary>Scrubs headers, masking any header listed in <see cref="TelescopeOptions.HiddenRequestHeaders"/>.</summary>
    public JsonObject ScrubHeaders(IEnumerable<KeyValuePair<string, string>> headers)
    {
        var result = new JsonObject();
        foreach (var (key, value) in headers)
        {
            var lower = key.ToLowerInvariant();
            if (_options.HiddenRequestHeaders.Contains(lower))
                result[lower] = Mask;
            else
                result[lower] = ScrubString(value);
        }
        return result;
    }

    /// <summary>Scrubs a parameter dictionary (form/query/payload), masking hidden keys.</summary>
    public JsonObject ScrubParameters(IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        var result = new JsonObject();
        foreach (var (key, value) in parameters)
        {
            if (IsHiddenParameter(key))
                result[key] = Mask;
            else
                result[key] = value is null ? null : ScrubString(value);
        }
        return result;
    }

    /// <summary>Scrubs a JSON payload (request or response), masking hidden parameter keys recursively.</summary>
    public JsonNode? ScrubJsonPayload(string? rawJson, int maxBytes, bool isResponse)
    {
        if (string.IsNullOrEmpty(rawJson))
            return null;

        var byteCount = Encoding.UTF8.GetByteCount(rawJson);
        if (byteCount > maxBytes)
            return JsonValue.Create($"Payload exceeded size limit ({maxBytes / 1024} KB).");

        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount);
        var written = 0;
        try
        {
            written = Encoding.UTF8.GetBytes(rawJson, rented);
            var outBuf = new System.Buffers.ArrayBufferWriter<byte>(Math.Min(Math.Max(written, 256), maxBytes));
            using (var writer = new Utf8JsonWriter(outBuf))
            {
                WriteScrubbedJsonUtf8(writer, rented.AsSpan(0, written), maxBytes, isResponse);
                writer.Flush();
            }
            return JsonNode.Parse(outBuf.WrittenSpan);
        }
        catch
        {
            return JsonValue.Create(ScrubUnparseableJsonText(rawJson, maxBytes, isResponse));
        }
        finally
        {
            if (written > 0)
                rented.AsSpan(0, written).Clear();
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Masks every session value while retaining session keys.</summary>
    public JsonObject ScrubSession(IEnumerable<string> keys)
    {
        var obj = new JsonObject();
        foreach (var key in keys)
            obj[key] = Mask;
        return obj;
    }

    /// <summary>
    /// Scrubs SQL query bindings: preserves normal bindings (Laravel behavior), masks all when
    /// <see cref="TelescopeOptions.HideQueryBindings"/> is true, and always scrubs bindings whose parameter name,
    /// inferred SQL column name, or value indicates a secret.
    /// </summary>
    public JsonObject ScrubQueryBindings(string sql, IReadOnlyList<QueryParameter> parameters)
    {
        var bindings = new JsonObject();
        if (parameters.Count == 0)
            return bindings;

        var secretParams = FindSecretParametersInSql(sql);
        foreach (var param in parameters)
        {
            var cleanName = param.Name.TrimStart('@', '$', ':', '?');
            if (_options.HideQueryBindings ||
                IsHiddenParameter(cleanName) ||
                LooksLikeSecretName(cleanName) ||
                secretParams.Contains(param.Name) ||
                secretParams.Contains(cleanName))
            {
                bindings[param.Name] = Mask;
                continue;
            }

            if (param.Value is null)
            {
                bindings[param.Name] = null;
                continue;
            }

            var str = param.Value.ToString() ?? string.Empty;
            if (LooksLikeSecretValue(str))
                bindings[param.Name] = Mask;
            else
                bindings[param.Name] = ScrubString(str);
        }

        return bindings;
    }

    /// <summary>Scrubs hidden query-string parameter values and literal secrets from a URI.</summary>
    public string ScrubUri(string uri)
    {
        if (string.IsNullOrEmpty(uri))
            return uri;

        var qIdx = uri.IndexOf('?');
        if (qIdx < 0)
            return ScrubString(uri);

        var path = ScrubString(uri[..qIdx]);
        var queryPart = uri[(qIdx + 1)..];
        var hashIdx = queryPart.IndexOf('#');
        var fragment = string.Empty;
        if (hashIdx >= 0)
        {
            fragment = queryPart[hashIdx..];
            queryPart = queryPart[..hashIdx];
        }

        if (queryPart.Length == 0)
            return path + "?" + ScrubString(fragment);

        var pairs = queryPart.Split('&');
        for (var i = 0; i < pairs.Length; i++)
        {
            var pair = pairs[i];
            var eqIdx = pair.IndexOf('=');
            if (eqIdx < 0)
            {
                pairs[i] = ScrubString(pair);
                continue;
            }

            var rawKey = pair[..eqIdx];
            var decodedKey = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
            var rawVal = pair[(eqIdx + 1)..];
            if (IsHiddenParameter(decodedKey) || IsHiddenParameter(rawKey))
                pairs[i] = $"{rawKey}={Mask}";
            else
                pairs[i] = $"{rawKey}={ScrubString(rawVal)}";
        }

        return path + "?" + string.Join('&', pairs) + ScrubString(fragment);
    }

    /// <summary>Scrubs known literal secrets (<c>APP_KEY</c>, connection strings) and Bearer/Password patterns from text.</summary>
    public string ScrubString(string input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = input;
        foreach (var secret in _options.SecretsToScrub)
        {
            if (secret.Length >= 4 && result.Contains(secret, StringComparison.Ordinal))
                result = result.Replace(secret, Mask, StringComparison.Ordinal);
        }

        result = BearerTokenRegex().Replace(result, "Bearer " + Mask);
        result = ConnectionPasswordRegex().Replace(result, "$1" + Mask);
        result = UriCredentialsRegex().Replace(result, "$1" + Mask + "@");
        return result;
    }

    /// <summary>Truncates a string to at most <paramref name="maxBytes"/> UTF-8 bytes.</summary>
    public static string TruncateString(string input, int maxBytes)
    {
        if (maxBytes <= 0 || Encoding.UTF8.GetByteCount(input) <= maxBytes)
            return input;
        var maxChars = Math.Min(input.Length, maxBytes);
        while (maxChars > 0 && Encoding.UTF8.GetByteCount(input.AsSpan(0, maxChars)) > maxBytes)
            maxChars--;
        return input[..maxChars] + "... (truncated)";
    }

    private bool IsHiddenParameter(string name) =>
        _options.HiddenRequestParameters.Contains(name);

    private bool IsHiddenResponseParameter(string name) =>
        _options.HiddenResponseParameters.Contains(name) || _options.HiddenRequestParameters.Contains(name);

    private static bool LooksLikeSecretName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        foreach (var fragment in SecretColumnFragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private bool LooksLikeSecretValue(string value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        foreach (var secret in _options.SecretsToScrub)
        {
            if (secret.Length >= 4 && value.Contains(secret, StringComparison.Ordinal))
                return true;
        }
        if (value.StartsWith("base64:", StringComparison.OrdinalIgnoreCase) && value.Length > 20)
            return true;
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return true;
        if (ConnectionPasswordRegex().IsMatch(value))
            return true;
        return false;
    }

    private static HashSet<string> FindSecretParametersInSql(string sql)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(sql))
            return result;

        static void AddParam(HashSet<string> set, string param)
        {
            var p = param.Trim();
            if (p.Length > 1 && (p[0] is '@' or '$' or ':'))
            {
                set.Add(p);
                set.Add(p.TrimStart('@', '$', ':'));
            }
        }

        // 1. Match `column (= | != | <> | LIKE | ILIKE | SIMILAR TO | IS NOT DISTINCT FROM) @p0`
        foreach (Match match in SqlPredicateParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(col))
                AddParam(result, match.Groups["param"].Value);
        }

        // 1b. Match reversed `@p0 (= | != | <> | LIKE | ILIKE | SIMILAR TO | IS NOT DISTINCT FROM) [alias.]column`
        foreach (Match match in SqlReversedPredicateParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(col))
                AddParam(result, match.Groups["param"].Value);
        }

        // 1c. Match PostgreSQL `column (= | != | <> | LIKE | ILIKE) (ANY | ALL | SOME) (@p0)` and array operators `@>`, `<@`, `&&`
        foreach (Match match in SqlAnyAllParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(col))
                AddParam(result, match.Groups["param"].Value);
        }
        foreach (Match match in SqlArrayOpParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(col))
                AddParam(result, match.Groups["param"].Value);
        }
        foreach (Match match in SqlReversedArrayOpParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(col))
                AddParam(result, match.Groups["param"].Value);
        }

        // 2. Match `column [NOT] IN (@p0, @p1, ...)`
        foreach (Match match in SqlInParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (!LooksLikeSecretName(col))
                continue;
            foreach (var item in match.Groups["list"].Value.Split(','))
                AddParam(result, item);
        }

        // 2b. Match SQLite EF Core `Contains` shapes: `column [NOT] IN (SELECT ... FROM json_each(@p0) ...)` and `EXISTS (... FROM json_each(@p0) ... WHERE ... = column)`
        foreach (Match match in SqlInJsonEachRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(col))
                AddParam(result, match.Groups["param"].Value);
        }
        foreach (Match match in SqlJsonEachExistsRegex().Matches(sql))
        {
            var lhs = match.Groups["lhs"].Value.Trim('"', '`', '[', ']');
            var rhs = match.Groups["rhs"].Value.Trim('"', '`', '[', ']');
            if (LooksLikeSecretName(lhs) || LooksLikeSecretName(rhs))
                AddParam(result, match.Groups["param"].Value);
        }

        // 3. Match `column BETWEEN @p0 AND @p1`
        foreach (Match match in SqlBetweenParamRegex().Matches(sql))
        {
            var col = match.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (!LooksLikeSecretName(col))
                continue;
            AddParam(result, match.Groups["p1"].Value);
            AddParam(result, match.Groups["p2"].Value);
        }

        // 4. Match single-row and multi-row `INSERT INTO table (col1, password, ...) VALUES (@p0, @p1), (@p2, @p3), ...`
        foreach (Match insertMatch in SqlInsertHeaderRegex().Matches(sql))
        {
            var cols = insertMatch.Groups["cols"].Value.Split(',');
            var secretIndices = new List<int>();
            for (var i = 0; i < cols.Length; i++)
            {
                var col = cols[i].Trim().Trim('"', '`', '[', ']');
                if (LooksLikeSecretName(col))
                    secretIndices.Add(i);
            }
            if (secretIndices.Count == 0)
                continue;

            var pos = insertMatch.Index + insertMatch.Length;
            while (pos < sql.Length)
            {
                while (pos < sql.Length && (char.IsWhiteSpace(sql[pos]) || sql[pos] == ','))
                    pos++;
                if (pos >= sql.Length || sql[pos] != '(')
                    break;
                pos++; // skip '('
                var tupleStart = pos;
                var depth = 1;
                var inSingle = false;
                while (pos < sql.Length && depth > 0)
                {
                    var ch = sql[pos];
                    if (ch == '\'' && !inSingle) inSingle = true;
                    else if (ch == '\'' && inSingle)
                    {
                        if (pos + 1 < sql.Length && sql[pos + 1] == '\'') pos++;
                        else inSingle = false;
                    }
                    else if (!inSingle)
                    {
                        if (ch == '(') depth++;
                        else if (ch == ')') depth--;
                    }
                    pos++;
                }
                var tupleEnd = depth == 0 ? pos - 1 : pos;
                var vals = SplitTopLevelCsv(sql[tupleStart..tupleEnd]);
                foreach (var idx in secretIndices)
                {
                    if (idx < vals.Count)
                        AddParam(result, vals[idx]);
                }
            }
        }

        return result;
    }

    private static List<string> SplitTopLevelCsv(string text)
    {
        var items = new List<string>();
        var depth = 0;
        var inSingle = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\'' && !inSingle) inSingle = true;
            else if (ch == '\'' && inSingle)
            {
                if (i + 1 < text.Length && text[i + 1] == '\'') i++;
                else inSingle = false;
            }
            else if (!inSingle)
            {
                if (ch == '(') depth++;
                else if (ch == ')') depth--;
                else if (ch == ',' && depth == 0)
                {
                    items.Add(text[start..i].Trim());
                    start = i + 1;
                }
            }
        }
        if (start <= text.Length)
            items.Add(text[start..].Trim());
        return items;
    }

    private void ScrubPayloadNode(JsonNode node, bool isResponse, int depth)
    {
        if (node is JsonObject obj)
        {
            var keys = new List<string>(obj.Count);
            foreach (var kv in obj)
                keys.Add(kv.Key);

            foreach (var key in keys)
            {
                if (isResponse ? IsHiddenResponseParameter(key) : IsHiddenParameter(key))
                {
                    obj[key] = Mask;
                }
                else if (obj[key] is JsonValue val && val.TryGetValue<string>(out var s))
                {
                    var scrubbed = ScrubString(s);
                    if (!ReferenceEquals(scrubbed, s))
                        obj[key] = scrubbed;
                }
                else if (obj[key] is { } child)
                {
                    ScrubPayloadNode(child, isResponse, depth + 1);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JsonValue val && val.TryGetValue<string>(out var s))
                {
                    var scrubbed = ScrubString(s);
                    if (!ReferenceEquals(scrubbed, s))
                        arr[i] = scrubbed;
                }
                else if (arr[i] is { } child)
                {
                    ScrubPayloadNode(child, isResponse, depth + 1);
                }
            }
        }
    }

    private void ScrubNode(JsonNode node, int depth)
    {
        if (depth > 16)
            return;

        if (node is JsonObject obj)
        {
            var keys = new List<string>(obj.Count);
            foreach (var kv in obj)
                keys.Add(kv.Key);

            foreach (var key in keys)
            {
                if (obj[key] is JsonValue val && val.TryGetValue<string>(out var s))
                {
                    var scrubbed = ScrubString(s);
                    if (!ReferenceEquals(scrubbed, s))
                        obj[key] = scrubbed;
                }
                else if (obj[key] is { } child)
                {
                    ScrubNode(child, depth + 1);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JsonValue val && val.TryGetValue<string>(out var s))
                {
                    var scrubbed = ScrubString(s);
                    if (!ReferenceEquals(scrubbed, s))
                        arr[i] = scrubbed;
                }
                else if (arr[i] is { } child)
                {
                    ScrubNode(child, depth + 1);
                }
            }
        }
    }

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)((?:Password|Pwd)\s*=\s*)([^;,\s""'&]+)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex ConnectionPasswordRegex();

    [GeneratedRegex(@"(?i)((?:postgres(?:ql)?|redis|mysql|amqp|mongodb)://[^:@/\s]*:)([^@/\s]+)@", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex UriCredentialsRegex();

    [GeneratedRegex(@"(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s*(?:=|!=|<>|LIKE|ILIKE|SIMILAR\s+TO|IS\s+NOT\s+DISTINCT\s+FROM)\s*(?<param>[@$:][A-Za-z0-9_]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlPredicateParamRegex();

    [GeneratedRegex(@"(?<param>[@$:][A-Za-z0-9_]+)\s*(?:=|!=|<>|LIKE|ILIKE|SIMILAR\s+TO|IS\s+NOT\s+DISTINCT\s+FROM)\s*(?:[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?\s*\.\s*)?(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlReversedPredicateParamRegex();

    [GeneratedRegex(@"(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s*(?:=|!=|<>|LIKE|ILIKE)\s*(?:ANY|ALL|SOME)\s*\(\s*(?<param>[@$:][A-Za-z0-9_]+)(?:::[A-Za-z0-9_\[\]\s]+)?\s*\)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlAnyAllParamRegex();

    [GeneratedRegex(@"(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s*(?:@>|<@|&&)\s*(?<param>[@$:][A-Za-z0-9_]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlArrayOpParamRegex();

    [GeneratedRegex(@"(?<param>[@$:][A-Za-z0-9_]+)\s*(?:@>|<@|&&)\s*(?:[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?\s*\.\s*)?(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlReversedArrayOpParamRegex();

    [GeneratedRegex(@"(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s+(?:NOT\s+)?IN\s*\((?<list>[^)]+)\)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlInParamRegex();

    [GeneratedRegex(@"(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s+(?:NOT\s+)?IN\s*\(\s*SELECT\b[^)]*\bFROM\s+json_each\s*\(\s*(?<param>[@$:][A-Za-z0-9_]+)\s*\)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlInJsonEachRegex();

    [GeneratedRegex(@"json_each\s*\(\s*(?<param>[@$:][A-Za-z0-9_]+)\s*\)\s*(?:AS\s+)?[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?\s+WHERE\s+(?:[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?\s*\.\s*)?(?<lhs>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s*=\s*(?:[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?\s*\.\s*)?(?<rhs>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlJsonEachExistsRegex();

    [GeneratedRegex(@"(?<col>[""`\[]?[A-Za-z_][A-Za-z0-9_]*[""`\]]?)\s+BETWEEN\s+(?<p1>[@$:][A-Za-z0-9_]+)\s+AND\s+(?<p2>[@$:][A-Za-z0-9_]+)", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlBetweenParamRegex();

    [GeneratedRegex(@"INSERT\s+INTO\s+\S+\s*\((?<cols>[^)]+)\)\s*VALUES\s*", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlInsertHeaderRegex();
}
