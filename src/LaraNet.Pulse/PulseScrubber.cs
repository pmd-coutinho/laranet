using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Pulse;

/// <summary>
/// Pre-storage scrubber for Pulse keys (URLs, SQL statements, exception messages, cache keys).
/// Strips query strings from recorded URLs (matching Laravel Pulse) and masks literal secrets before storage.
/// </summary>
public sealed partial class PulseScrubber
{
    public const string Mask = "********";
    private readonly PulseOptions _options;

    public PulseScrubber(PulseOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Strips query strings and fragments from a URL (matching Laravel Pulse's <c>SlowRequests</c> / <c>SlowOutgoingRequests</c>),
    /// and scrubs any embedded credentials or configured secrets.
    /// </summary>
    public string ScrubUrl(string url, bool stripQueryString = true)
    {
        if (string.IsNullOrEmpty(url))
            return string.Empty;

        var cleaned = url;
        var hashIdx = cleaned.IndexOf('#');
        if (hashIdx >= 0)
            cleaned = cleaned[..hashIdx];

        var qIdx = cleaned.IndexOf('?');
        if (qIdx >= 0)
        {
            if (stripQueryString)
            {
                cleaned = cleaned[..qIdx];
            }
            else
            {
                var path = cleaned[..qIdx];
                var query = cleaned[(qIdx + 1)..];
                var pairs = query.Split('&');
                for (var i = 0; i < pairs.Length; i++)
                {
                    var eq = pairs[i].IndexOf('=');
                    var rawKey = eq >= 0 ? pairs[i][..eq] : pairs[i];
                    var key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                    if (_options.HiddenRequestParameters.Contains(key))
                        pairs[i] = eq >= 0 ? rawKey + "=" + Mask : rawKey;
                }
                cleaned = path + "?" + string.Join('&', pairs);
            }
        }

        return ScrubText(cleaned);
    }

    /// <summary>Scrubs literal secrets from SQL text (bindings are never stored by Pulse) and truncates if configured.</summary>
    public string ScrubSql(string sql, int? maxLength = null)
    {
        if (string.IsNullOrEmpty(sql))
            return string.Empty;

        var scrubbed = SqlSensitiveComparisonRegex().Replace(sql, m =>
        {
            var col = m.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (IsSensitiveColumn(col))
                return $"{m.Groups["prefix"].Value}'{Mask}'";
            return m.Value;
        });

        scrubbed = SqlSensitiveInRegex().Replace(scrubbed, m =>
        {
            var col = m.Groups["col"].Value.Trim('"', '`', '[', ']');
            if (IsSensitiveColumn(col))
                return $"{m.Groups["prefix"].Value}('{Mask}')";
            return m.Value;
        });

        scrubbed = ScrubInsertValues(scrubbed);

        scrubbed = ScrubText(scrubbed);
        if (maxLength is > 0 && scrubbed.Length > maxLength.Value)
            scrubbed = scrubbed[..maxLength.Value] + "...";
        return scrubbed;
    }

    private string ScrubInsertValues(string sql)
    {
        return SqlInsertHeaderRegex().Replace(sql, m =>
        {
            var colsRaw = m.Groups["cols"].Value;
            var cols = colsRaw.Split(',', StringSplitOptions.TrimEntries);
            var sensitiveIndices = new HashSet<int>();
            for (var i = 0; i < cols.Length; i++)
            {
                var col = cols[i].Trim('"', '`', '[', ']');
                if (IsSensitiveColumn(col))
                    sensitiveIndices.Add(i);
            }

            if (sensitiveIndices.Count == 0)
                return m.Value;

            var valuesPart = m.Groups["values"].Value;
            var scrubbedValues = ScrubValueTuples(valuesPart, sensitiveIndices);
            return $"{m.Groups["prefix"].Value}{scrubbedValues}";
        });
    }

    private static string ScrubValueTuples(string valuesPart, HashSet<int> sensitiveIndices)
    {
        var sb = new StringBuilder(valuesPart.Length);
        var i = 0;
        while (i < valuesPart.Length)
        {
            if (valuesPart[i] != '(')
            {
                sb.Append(valuesPart[i++]);
                continue;
            }

            // Parse a single VALUES (...) tuple respecting SQL single-quoted strings (with '' escapes) and nested parens.
            sb.Append('(');
            i++;
            var colIdx = 0;
            while (i < valuesPart.Length && valuesPart[i] != ')')
            {
                var start = i;
                var depth = 0;
                var inQuote = false;
                while (i < valuesPart.Length)
                {
                    var ch = valuesPart[i];
                    if (inQuote)
                    {
                        if (ch == '\'' && i + 1 < valuesPart.Length && valuesPart[i + 1] == '\'')
                            i += 2;
                        else if (ch == '\'')
                        {
                            inQuote = false;
                            i++;
                        }
                        else
                            i++;
                    }
                    else
                    {
                        if (ch == '\'')
                        {
                            inQuote = true;
                            i++;
                        }
                        else if (ch == '(')
                        {
                            depth++;
                            i++;
                        }
                        else if (ch == ')')
                        {
                            if (depth == 0) break;
                            depth--;
                            i++;
                        }
                        else if (ch == ',' && depth == 0)
                        {
                            break;
                        }
                        else
                        {
                            i++;
                        }
                    }
                }

                var rawVal = valuesPart[start..i];
                if (sensitiveIndices.Contains(colIdx))
                {
                    var trimmed = rawVal.Trim();
                    // Preserve SQL parameters (@p0, $1, ?) and NULL; mask literal values.
                    if (trimmed.StartsWith('@') || trimmed.StartsWith('$') || trimmed == "?"
                        || string.Equals(trimmed, "NULL", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append(rawVal);
                    }
                    else
                    {
                        var leadLen = rawVal.Length - rawVal.TrimStart().Length;
                        var trailLen = rawVal.Length - rawVal.TrimEnd().Length;
                        sb.Append(rawVal.AsSpan(0, leadLen));
                        sb.Append('\'').Append(Mask).Append('\'');
                        if (trailLen > 0)
                            sb.Append(rawVal.AsSpan(rawVal.Length - trailLen));
                    }
                }
                else
                {
                    sb.Append(rawVal);
                }

                colIdx++;
                if (i < valuesPart.Length && valuesPart[i] == ',')
                {
                    sb.Append(',');
                    i++;
                }
            }

            if (i < valuesPart.Length && valuesPart[i] == ')')
            {
                sb.Append(')');
                i++;
            }
        }
        return sb.ToString();
    }

    private bool IsSensitiveColumn(string columnName)
    {
        if (string.IsNullOrEmpty(columnName))
            return false;
        if (_options.HiddenRequestParameters.Contains(columnName))
            return true;
        foreach (var hidden in _options.HiddenRequestParameters)
        {
            if (hidden.Length >= 4 && columnName.Contains(hidden, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Scrubs literal secrets, bearer tokens, connection passwords, and URI credentials from any recorded key.</summary>
    public string ScrubText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = text;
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
    public static string TruncateUtf8(string input, int maxBytes)
    {
        if (maxBytes <= 0 || Encoding.UTF8.GetByteCount(input) <= maxBytes)
            return input;
        var len = Math.Min(input.Length, maxBytes);
        while (len > 0 && Encoding.UTF8.GetByteCount(input.AsSpan(0, len)) > maxBytes)
            len--;
        return input[..len];
    }

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)((?:Password|Pwd)\s*=\s*)([^;,\s""'&]+)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex ConnectionPasswordRegex();

    [GeneratedRegex(@"(?i)((?:postgres(?:ql)?|redis|mysql|amqp|mongodb|https?)://[^:@/\s]*:)([^@/\s]+)@", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex UriCredentialsRegex();

    [GeneratedRegex(@"(?i)(?<prefix>(?:[""`\[]?\w+[""`\]]?\.)?(?<col>[""`\[]?\w+[""`\]]?)\s*(?:=|!=|<>|LIKE|ILIKE)\s*)'(?:''|[^'])*'", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlSensitiveComparisonRegex();

    [GeneratedRegex(@"(?i)(?<prefix>(?:[""`\[]?\w+[""`\]]?\.)?(?<col>[""`\[]?\w+[""`\]]?)\s+(?:NOT\s+)?IN\s*)\((?:\s*'(?:''|[^'])*'\s*,?)*\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlSensitiveInRegex();

    [GeneratedRegex(@"(?is)(?<prefix>INSERT\s+(?:OR\s+\w+\s+)?INTO\s+[""`\[]?\w+[""`\]]?(?:\.[""`\[]?\w+[""`\]]?)?\s*\((?<cols>[^)]+)\)\s*VALUES\s*)(?<values>\((?:[^;]|'(?:''|[^'])*')+\))", RegexOptions.None, matchTimeoutMilliseconds: 200)]
    private static partial Regex SqlInsertHeaderRegex();
}
