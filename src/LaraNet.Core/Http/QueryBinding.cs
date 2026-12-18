using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace LaraNet.Core.Http;

/// <summary>
/// Helpers called by generated dispatchers to bind a <c>[FromQuery]</c> object. Every parse uses the invariant
/// culture and reads the string the query parser already allocated, through a span where the API takes one.
/// </summary>
public static class QueryBinding
{
    // One format per fraction length: "F" would also accept a bare trailing dot.
    private static readonly string[] DateTimeOffsetFormats =
    [
        "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.fK",
        "yyyy-MM-dd'T'HH:mm:ss.ffK",
        "yyyy-MM-dd'T'HH:mm:ss.fffK",
        "yyyy-MM-dd'T'HH:mm:ss.ffffK",
        "yyyy-MM-dd'T'HH:mm:ss.fffffK",
        "yyyy-MM-dd'T'HH:mm:ss.ffffffK",
        "yyyy-MM-dd'T'HH:mm:ss.fffffffK",
    ];

    /// <summary>
    /// Reads one query value. Returns false for a missing key (the member keeps its default) and for a repeated
    /// key, which also records <paramref name="repeatedMessage"/> under <paramref name="key"/>. An empty value
    /// (<c>?limit=</c>) is a value: a string member receives it, and every other kind fails to parse it.
    /// </summary>
    public static bool TryGet(
        Request request,
        string key,
        string repeatedMessage,
        ref Dictionary<string, string[]>? errors,
        [NotNullWhen(true)] out string? value)
    {
        var values = request.QueryValues(key);
        switch (values.Count)
        {
            case 0:
                value = null;
                return false;
            case 1:
                value = values[0] ?? string.Empty;
                return true;
            default:
                AddError(ref errors, key, repeatedMessage);
                value = null;
                return false;
        }
    }

    /// <summary>Records a binding error. The first error of a key wins.</summary>
    public static void AddError(ref Dictionary<string, string[]>? errors, string key, string message)
    {
        errors ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
        errors.TryAdd(key, [message]);
    }

    /// <summary>A 422 for binding errors on a query type that does not implement <see cref="IFormRequest"/>.</summary>
    public static Response Failed(Dictionary<string, string[]> errors) => Response.ValidationFailed(errors);

    /// <summary>
    /// Runs <see cref="IFormRequest.Validate"/> on a bound query object, even when binding failed (a member that
    /// failed keeps its default, as if the key were missing), and merges the binding errors: the keys
    /// <c>Validate()</c> returned come first, and a binding error replaces <c>Validate()</c>'s message for its key.
    /// Returns null when there is nothing to report.
    /// </summary>
    [Obsolete("Validates without authorizing: the query form's Authorize(Request) is not checked, because there is no request. Use LocalizedValidation.ValidateQuery or ValidateAndMerge with the request, or check form.Authorize(request) yourself.")]
    public static Response? Validate(IFormRequest query, Dictionary<string, string[]>? bindingErrors)
        => ValidateAndMerge(query, bindingErrors) is { } errors ? Failed(errors) : null;

    /// <summary>Validate once. The result can belong to the validator, so copy it before adding required errors.</summary>
    [Obsolete("Validates without authorizing: the query form's Authorize(Request) is not checked, because there is no request. Use LocalizedValidation.ValidateQuery or ValidateAndMerge with the request, or check form.Authorize(request) yourself.")]
    public static Dictionary<string, string[]>? ValidateAndMerge(IFormRequest query, Dictionary<string, string[]>? bindingErrors)
    {
        var errors = Validation.FormValidation.Run(query, Localization.ValidationMessages.Default);
        if (errors is not { Count: > 0 })
            return bindingErrors;
        if (bindingErrors is null)
            return errors;
        var merged = new Dictionary<string, string[]>(errors, StringComparer.Ordinal);
        foreach (var (key, messages) in bindingErrors)
            merged[key] = messages;
        return merged;
    }

    /// <summary>Compatibility for earlier dispatchers that append required errors directly.</summary>
    [Obsolete("Validates without authorizing: the query form's Authorize(Request) is not checked, because there is no request. Use LocalizedValidation.ValidateAndMerge with the request.")]
    public static Dictionary<string, string[]>? CollectErrors(IFormRequest query, Dictionary<string, string[]>? bindingErrors)
#pragma warning disable CS0618 // one obsolete helper calls another
        => ValidateAndMerge(query, bindingErrors) is { } errors ? new(errors, StringComparer.Ordinal) : null;
#pragma warning restore CS0618

    public static bool TryParseBoolean(string value, out bool result)
    {
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }
        result = false;
        return value.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Digits with an optional leading '-'. No '+', whitespace, NUL, decimals or thousands separators.</summary>
    public static bool TryParseInt32(string value, out int result)
    {
        if (IsRejectedNumber(value))
        {
            result = 0;
            return false;
        }
        return int.TryParse(value.AsSpan(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
    }

    /// <summary>Digits with an optional leading '-'. No '+', whitespace, NUL, decimals or thousands separators.</summary>
    public static bool TryParseInt64(string value, out long result)
    {
        if (IsRejectedNumber(value))
        {
            result = 0;
            return false;
        }
        return long.TryParse(value.AsSpan(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
    }

    /// <summary>Digits, an optional leading '-' and a decimal point. No '+', exponent or whitespace.</summary>
    public static bool TryParseDecimal(string value, out decimal result)
    {
        if (IsRejectedNumber(value))
        {
            result = 0;
            return false;
        }
        return decimal.TryParse(value.AsSpan(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out result);
    }

    /// <summary>
    /// Accepts an optional leading '-', a decimal point and an exponent (whose own sign may be '+': 1e+3).
    /// A leading '+', NaN and infinities are rejected.
    /// </summary>
    public static bool TryParseDouble(string value, out double result)
    {
        if (IsRejectedNumber(value))
        {
            result = 0;
            return false;
        }
        return double.TryParse(value.AsSpan(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
               CultureInfo.InvariantCulture, out result) && double.IsFinite(result);
    }

    // .NET's parsers ignore trailing NUL characters ("5\0" parses as 5); the query binder does not.
    private static bool IsRejectedNumber(string value) => (value.Length > 0 && value[0] == '+') || value.Contains('\0');

    public static bool TryParseGuid(string value, out Guid result)
    {
        if (value.Contains('\0'))
        {
            result = default;
            return false;
        }
        return Guid.TryParse(value.AsSpan(), out result);
    }

    /// <summary>Accepts <c>yyyy-MM-dd</c> only.</summary>
    public static bool TryParseDateOnly(string value, out DateOnly result)
    {
        if (value.Contains('\0'))
        {
            result = default;
            return false;
        }
        return DateOnly.TryParseExact(value.AsSpan(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    }

    /// <summary>
    /// Accepts ISO 8601 <c>yyyy-MM-ddTHH:mm[:ss[.fffffff]]</c> (one to seven fraction digits) followed by <c>Z</c>,
    /// an offset written <c>+hh:mm</c> or <c>-hh:mm</c>, or nothing, which is read as UTC. Clients must send
    /// <c>+</c> as <c>%2B</c>; a raw <c>+</c> decodes to a space.
    /// </summary>
    public static bool TryParseDateTimeOffset(string value, out DateTimeOffset result)
    {
        if (value.Contains('\0') || !HasIsoOffsetOrNone(value))
        {
            result = default;
            return false;
        }
        return DateTimeOffset.TryParseExact(value.AsSpan(), DateTimeOffsetFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out result);
    }

    // The format specifier K also accepts "+0100" and "+01"; the documented form is Z or +hh:mm.
    private static bool HasIsoOffsetOrNone(string value)
    {
        var t = value.IndexOf('T');
        if (t < 0)
            return false;
        var time = value.AsSpan(t + 1);
        if (time.Length > 0 && time[^1] == 'Z')
            return time[..^1].IndexOfAny('+', '-') < 0;
        var sign = time.IndexOfAny('+', '-');
        if (sign < 0)
            return true;
        var offset = time[sign..];
        return offset.Length == 6 && offset[3] == ':' &&
            char.IsAsciiDigit(offset[1]) && char.IsAsciiDigit(offset[2]) &&
            char.IsAsciiDigit(offset[4]) && char.IsAsciiDigit(offset[5]);
    }
}
