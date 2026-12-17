// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Validation\Concerns\ValidatesAttributes.
// See THIRD-PARTY-NOTICES.md.
using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using LaraNet.Core.Validation.Internal;

namespace LaraNet.Core.Validation;

// Laravel's ValidatesAttributes, rule by rule (12.x). Each case keeps Laravel's order of checks.
public sealed partial class Validator
{
    private static readonly object[] AcceptedValues = ["yes", "on", "1", 1L, true, "true"];
    private static readonly object[] DeclinedValues = ["no", "off", "0", 0L, false, "false"];

    // /\A[\pL\pM(\pN_-)]+\z/u by code point, so letters outside the BMP count (a .NET regex sees surrogate halves).
    private static bool OnlyUnicode(string value, bool numbers, bool dash)
    {
        if (value.Length == 0)
            return false;
        for (var i = 0; i < value.Length;)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                return false; // invalid UTF-8 in PHP: preg_match fails
            i += consumed;
            var category = Rune.GetUnicodeCategory(rune);
            var ok = category switch
            {
                UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                    or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => true,
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => true,
                UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => numbers,
                _ => dash && (rune.Value == '_' || rune.Value == '-'),
            };
            if (!ok)
                return false;
        }
        return true;
    }

    // Laravel's requireParameterCount calls: the rules that throw when given fewer parameters.
    private static readonly Dictionary<string, int> RequiredParameterCounts = new(StringComparer.Ordinal)
    {
        ["AcceptedIf"] = 2, ["After"] = 1, ["AfterOrEqual"] = 1, ["Before"] = 1, ["BeforeOrEqual"] = 1, ["Between"] = 2,
        ["DateEquals"] = 1, ["DateFormat"] = 1, ["Decimal"] = 1, ["DeclinedIf"] = 2, ["Different"] = 1, ["Digits"] = 1,
        ["DigitsBetween"] = 2, ["Dimensions"] = 1, ["Encoding"] = 1, ["ExcludeIf"] = 2, ["ExcludeUnless"] = 2,
        ["ExcludeWith"] = 1, ["ExcludeWithout"] = 1, ["Exists"] = 1, ["Gt"] = 1, ["Gte"] = 1, ["InArray"] = 1, ["Lt"] = 1,
        ["Lte"] = 1, ["Max"] = 1, ["MaxDigits"] = 1, ["Min"] = 1, ["MinDigits"] = 1, ["MissingIf"] = 2,
        ["MissingUnless"] = 2, ["MissingWith"] = 1, ["MissingWithAll"] = 1, ["MultipleOf"] = 1, ["NotRegex"] = 1,
        ["PresentIf"] = 2, ["PresentUnless"] = 2, ["PresentWith"] = 1, ["PresentWithAll"] = 1, ["ProhibitedIf"] = 2,
        ["ProhibitedIfAccepted"] = 1, ["ProhibitedIfDeclined"] = 1, ["ProhibitedUnless"] = 2, ["Regex"] = 1,
        ["RequiredIf"] = 2, ["RequiredIfAccepted"] = 1, ["RequiredIfDeclined"] = 1, ["RequiredUnless"] = 2, ["Same"] = 1,
        ["Size"] = 1, ["Unique"] = 1,
    };

    private bool ValidateBuiltIn(string rule, string attribute, object? value, string[] p)
    {
        if (RequiredParameterCounts.TryGetValue(rule, out var needed) && p.Length < needed)
            throw new InvalidOperationException($"Validation rule {RuleSyntax.Snake(rule)} requires at least {needed} parameters.");
        switch (rule)
        {
            case "Accepted":
                return ValidateRequired(value) && Php.InArray(value, AcceptedValues, strict: true);
            case "AcceptedIf":
                return !DependentMatches(p) || (ValidateRequired(value) && Php.InArray(value, AcceptedValues, strict: true));
            case "ActiveUrl":
                return ValidateActiveUrl(value);
            case "After":
                return CompareDates(attribute, value, p, ">");
            case "AfterOrEqual":
                return CompareDates(attribute, value, p, ">=");
            case "Alpha":
                return value is string alpha && (p.Length > 0 && p[0] == "ascii"
                    ? OnlyAscii(alpha, numbers: false, dash: false)
                    : OnlyUnicode(alpha, numbers: false, dash: false));
            case "AlphaDash":
                return (value is string || Php.IsNumeric(value)) && (p.Length > 0 && p[0] == "ascii"
                    ? OnlyAscii(Php.ToString(value), numbers: true, dash: true)
                    : OnlyUnicode(Php.ToString(value), numbers: true, dash: true));
            case "AlphaNum":
                return (value is string || Php.IsNumeric(value)) && (p.Length > 0 && p[0] == "ascii"
                    ? OnlyAscii(Php.ToString(value), numbers: true, dash: false)
                    : OnlyUnicode(Php.ToString(value), numbers: true, dash: false));
            case "Array":
                return value is ValidationArray array && (p.Length == 0 || AllKeysIn(array, p));
            case "Ascii":
                return value is string ascii && ascii.All(static c => c < 128);
            case "Bail" or "Nullable" or "Sometimes":
                return true;
            case "Before":
                return CompareDates(attribute, value, p, "<");
            case "BeforeOrEqual":
                return CompareDates(attribute, value, p, "<=");
            case "Between":
                if (TryCompareIntSize(attribute, value, out var betweenSize) &&
                    long.TryParse(p[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var betweenLo) &&
                    long.TryParse(p[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var betweenHi))
                    return betweenSize >= betweenLo && betweenSize <= betweenHi;
                return TrySize(attribute, value, out var betweenNumber) && betweenNumber.CompareTo(Number(p[0])) >= 0 && betweenNumber.CompareTo(Number(p[1])) <= 0;
            case "Boolean":
                return p.Length > 0 && p[0] == "strict"
                    ? value is bool
                    : value is bool or 0L or 1L or 0 or 1 or "0" or "1";
            case "Confirmed":
                return Php.StrictEquals(value, Arr.Get(_data, p.Length > 0 ? p[0] : attribute + "_confirmation"));
            case "Contains":
                return value is ValidationArray contains && ContainsAll(contains, p);
            case "DoesntContain":
                return value is ValidationArray doesnt && !ContainsAny(doesnt, p);
            case "CurrentPassword":
                return (GetService<ICurrentPasswordVerifier>() ?? throw new InvalidOperationException("The current_password rule needs an ICurrentPasswordVerifier service."))
                    .Check(value, p.Length > 0 ? p[0] : null);
            case "Date":
                return value is DateTimeOffset or DateTime || ((value is string || Php.IsNumeric(value)) && PhpDate.IsValidDate(Php.ToString(value)));
            case "DateEquals":
                return CompareDates(attribute, value, p, "=");
            case "DateFormat":
                return ValidateDateFormat(value, p);
            case "Decimal":
                return ValidateDecimal(value, p);
            case "Declined":
                return ValidateRequired(value) && Php.InArray(value, DeclinedValues, strict: true);
            case "DeclinedIf":
                return !DependentMatches(p) || (ValidateRequired(value) && Php.InArray(value, DeclinedValues, strict: true));
            case "Different":
                foreach (var other in p)
                {
                    if (Arr.Has(_data, other) && Php.StrictEquals(value, Arr.Get(_data, other)))
                        return false;
                }
                return true;
            case "Digits":
                return (Php.IsNumeric(value) || value is string) && OnlyDigits(value) && Php.ToString(value).Length == (int)Php.ToDouble(p[0]);
            case "DigitsBetween":
            {
                // strlen((string) $value): an array is PHP's "Array to string conversion" warning, which a Laravel
                // application turns into an ErrorException (a 500, not a validation message).
                if (value is ValidationArray)
                    throw new InvalidOperationException("Array to string conversion (digits_between on an array).");
                var length = Php.ToString(value).Length;
                return OnlyDigits(value) && length >= Php.ToDouble(p[0]) && length <= Php.ToDouble(p[1]);
            }
            case "Dimensions":
                return ValidateDimensions(attribute, value, p);
            case "Distinct":
                return ValidateDistinct(attribute, value, p);
            case "DoesntEndWith":
                return (value is string || Php.IsNumeric(value)) && !HasAffix(Php.ToString(value), p, suffix: true);
            case "DoesntStartWith":
                return (value is string || Php.IsNumeric(value)) && !HasAffix(Php.ToString(value), p, suffix: false);
            case "Email":
                return value is string email && EmailValidation.IsValid(email, p, this);
            case "Encoding":
                return ValidateEncoding(value, p[0]);
            case "EndsWith":
                return (value is string || Php.IsNumeric(value)) && HasAffix(Php.ToString(value), p, suffix: true);
            case "Exclude":
                return false;
            case "ExcludeIf":
                return !Arr.Has(_data, p[0]) || !DependentMatches(p);
            case "ExcludeUnless":
                return DependentMatches(p);
            case "ExcludeWith":
                return !Arr.Has(_data, p[0]);
            case "ExcludeWithout":
                return !AnyFailingRequired(p);
            case "Exists":
                return ValidateExists(attribute, value, p);
            case "Extensions":
                return value is ValidationFile { IsValid: true } extensionFile && !ShouldBlockPhpUpload(extensionFile, p) &&
                       p.Contains(extensionFile.ClientExtension.ToLowerInvariant());
            case "File":
                return value is ValidationFile { IsValid: true };
            case "Filled":
                return !Arr.Has(_data, attribute) || ValidateRequired(value);
            case "Gt":
                return CompareToOther(attribute, value, p[0], "Gt", static c => c > 0);
            case "Gte":
                return CompareToOther(attribute, value, p[0], "Gte", static c => c >= 0);
            case "Lt":
                return CompareToOther(attribute, value, p[0], "Lt", static c => c < 0);
            case "Lte":
                return CompareToOther(attribute, value, p[0], "Lte", static c => c <= 0);
            case "HexColor":
                return value is string hex && Regex.IsMatch(hex, "^#(?:(?:[0-9a-f]{3}){1,2}|(?:[0-9a-f]{4}){1,2})\\z", RegexOptions.IgnoreCase);
            case "Image":
            {
                var mimes = new List<string> { "jpg", "jpeg", "png", "gif", "bmp", "webp" };
                if (p.Contains("allow_svg"))
                    mimes.Add("svg");
                return ValidateMimes(value, [.. mimes]);
            }
            case "In":
                if (value is ValidationArray inArray && HasRule(attribute, "Array"))
                {
                    if (inArray.Any(static i => i.Value is ValidationArray))
                        return false;
                    return AllValuesIn(inArray, p);
                }
                return value is not ValidationArray && Array.IndexOf(p, Php.ToString(value)) >= 0;
            case "InArray":
                return ValidateInArray(value, p[0]);
            case "InArrayKeys":
                return value is ValidationArray keysArray && p.Length > 0 && p.Any(keysArray.ContainsKey);
            case "Integer":
                return p.Length > 0 && p[0] == "strict" ? value is long or int : Php.FilterInt(value);
            case "Ip":
                return Php.FilterIp(value);
            case "Ipv4":
                return Php.FilterIp(value, v4: true, v6: false);
            case "Ipv6":
                return Php.FilterIp(value, v4: false, v6: true);
            case "Json":
                return ValidateJson(value);
            case "List":
                return value is ValidationArray list && list.IsList;
            case "Lowercase":
                return value is string lower && Php.Lower(lower) == lower;
            case "Uppercase":
                return value is string upper && Php.Upper(upper) == upper;
            case "MacAddress":
                return Php.FilterMac(value);
            case "Max":
                if (value is ValidationFile { IsValid: false })
                    return false;
                if (TryCompareIntSize(attribute, value, out var maxSize) &&
                    long.TryParse(p[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var maxLimit))
                    return maxSize <= maxLimit;
                return TrySize(attribute, value, out var maxNumber) && maxNumber.CompareTo(Number(p[0])) <= 0;
            case "MaxDigits":
                return (value is string || Php.IsNumeric(value)) && OnlyDigits(value) && Php.ToString(value).Length <= Php.ToDouble(p[0]);
            case "Mimes":
                return ValidateMimes(value, p);
            case "Mimetypes":
                return value is ValidationFile { IsValid: true } typed && !ShouldBlockPhpUpload(typed, p) && typed.Path.Length > 0 &&
                       (p.Contains(typed.MimeType) || p.Contains(typed.MimeType.Split('/')[0] + "/*"));
            case "Min":
                if (TryCompareIntSize(attribute, value, out var minSize) &&
                    long.TryParse(p[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var minLimit))
                    return minSize >= minLimit;
                return TrySize(attribute, value, out var minNumber) && minNumber.CompareTo(Number(p[0])) >= 0;
            case "MinDigits":
                return (value is string || Php.IsNumeric(value)) && OnlyDigits(value) && Php.ToString(value).Length >= Php.ToDouble(p[0]);
            case "Missing":
                return !Arr.Has(_data, attribute);
            case "MissingIf":
                return !DependentMatches(p) || !Arr.Has(_data, attribute);
            case "MissingUnless":
                return DependentMatches(p) || !Arr.Has(_data, attribute);
            case "MissingWith":
                return !Arr.HasAny(_data, p) || !Arr.Has(_data, attribute);
            case "MissingWithAll":
                return !Arr.HasAll(_data, p) || !Arr.Has(_data, attribute);
            case "MultipleOf":
                return ValidateMultipleOf(attribute, value, p[0]);
            case "NotIn":
                foreach (var element in value is ValidationArray notIn ? notIn.Select(static i => i.Value) : [value])
                {
                    if (ValueMatchesAnyParameter(element, p))
                        return false;
                }
                return true;
            case "NotRegex":
                // preg_match(...) === 0: a match that hits the backtracking limit (false) fails.
                return (value is string || Php.IsNumeric(value)) && PcreRegex.Get(p[0]).Match(Php.ToString(value), RegexBudgetInstance) == 0;
            case "Regex":
                // preg_match(...) > 0.
                return (value is string || Php.IsNumeric(value)) && PcreRegex.Get(p[0]).Match(Php.ToString(value), RegexBudgetInstance) == 1;
            case "Numeric":
                return !(p.Length > 0 && p[0] == "strict" && value is string) && Php.IsNumeric(value);
            case "Present":
                return Arr.Has(_data, attribute);
            case "PresentIf":
                return !DependentMatches(p) || Arr.Has(_data, attribute);
            case "PresentUnless":
                return DependentMatches(p) || Arr.Has(_data, attribute);
            case "PresentWith":
                return !Arr.HasAny(_data, p) || Arr.Has(_data, attribute);
            case "PresentWithAll":
                return !Arr.HasAll(_data, p) || Arr.Has(_data, attribute);
            case "Prohibited":
                return !ValidateRequired(value);
            case "ProhibitedIf":
                return !DependentMatches(p) || !ValidateRequired(value);
            case "ProhibitedIfAccepted":
                return !Accepted(GetValue(p[0])) || !ValidateRequired(value);
            case "ProhibitedIfDeclined":
                return !Declined(GetValue(p[0])) || !ValidateRequired(value);
            case "ProhibitedUnless":
                return DependentMatches(p) || !ValidateRequired(value);
            case "Prohibits":
                if (ValidateRequired(value))
                {
                    foreach (var other in p)
                    {
                        if (ValidateRequired(Arr.Get(_data, other)))
                            return false;
                    }
                }
                return true;
            case "Required":
                return ValidateRequired(value);
            case "RequiredArrayKeys":
                return value is ValidationArray required && p.All(required.ContainsKey);
            case "RequiredIf":
                return !Arr.Has(_data, p[0]) || !DependentMatches(p) || ValidateRequired(value);
            case "RequiredIfAccepted":
                return !Accepted(GetValue(p[0])) || ValidateRequired(value);
            case "RequiredIfDeclined":
                return !Declined(GetValue(p[0])) || ValidateRequired(value);
            case "RequiredUnless":
                return DependentMatches(p) || ValidateRequired(value);
            case "RequiredWith":
                return AllFailingRequired(p) || ValidateRequired(value);
            case "RequiredWithAll":
                return AnyFailingRequired(p) || ValidateRequired(value);
            case "RequiredWithout":
                return !AnyFailingRequired(p) || ValidateRequired(value);
            case "RequiredWithoutAll":
                return !AllFailingRequired(p) || ValidateRequired(value);
            case "Same":
                return Php.StrictEquals(value, Arr.Get(_data, p[0]));
            case "Size":
                if (TryCompareIntSize(attribute, value, out var eqSize) &&
                    long.TryParse(p[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var eqTarget))
                    return eqSize == eqTarget;
                return TrySize(attribute, value, out var sizeNumber) && sizeNumber.CompareTo(Number(p[0])) == 0;
            case "StartsWith":
                return (value is string || Php.IsNumeric(value)) && HasAffix(Php.ToString(value), p, suffix: false);
            case "String":
                return value is string;
            case "Timezone":
                return value is string zone && Timezones.IsValid(zone, p.Length > 0 ? p[0] : "all", p.Length > 1 ? p[1] : null);
            case "Ulid":
                return value is string ulid && ulid.Length == 26 && ulid[0] <= '7' && ulid.All(static c => "0123456789ABCDEFGHJKMNPQRSTVWXYZabcdefghjkmnpqrstvwxyz".Contains(c));
            case "Unique":
                return ValidateUnique(attribute, value, p);
            case "Url":
                return value is string url && UrlValidation.IsUrl(url, p, RegexBudgetInstance);
            case "Uuid":
                return value is string uuid && UuidValidation.IsUuid(uuid, p.Length == 1 ? p[0] : null);
            default:
                if (Extensions.TryGetValue(rule, out var extension))
                    return extension.Callback(ReplacePlaceholderInString(attribute), value, p, this);
                throw new InvalidOperationException($"Method Validator::validate{rule} does not exist.");
        }
    }

    /// <summary>Laravel's <c>validateRequired</c>.</summary>
    internal static bool ValidateRequired(object? value) => value switch
    {
        null => false,
        string text => RuleSyntax.PhpTrim(text).Length != 0,
        ValidationArray array => array.Count >= 1,
        ValidationFile file => file.Path.Length != 0,
        _ => true,
    };

    private static bool Accepted(object? value) => ValidateRequired(value) && Php.InArray(value, AcceptedValues, strict: true);

    private static bool Declined(object? value) => ValidateRequired(value) && Php.InArray(value, DeclinedValues, strict: true);

    private bool AnyFailingRequired(string[] attributes)
    {
        foreach (var key in attributes)
        {
            if (!ValidateRequired(GetValue(key)))
                return true;
        }
        return false;
    }

    private bool AllFailingRequired(string[] attributes)
    {
        foreach (var key in attributes)
        {
            if (ValidateRequired(GetValue(key)))
                return false;
        }
        return true;
    }

    // parseDependentRuleParameters + in_array($other, $values, is_bool($other) || is_null($other)).
    private bool DependentMatches(string[] parameters)
    {
        var other = Arr.Get(_data, parameters[0]);
        var values = new object?[parameters.Length - 1];
        var toBoolean = other is bool || HasRule(parameters[0], "Boolean");
        for (var i = 1; i < parameters.Length; i++)
        {
            object? v = parameters[i];
            if (toBoolean)
                v = parameters[i] switch { "true" => true, "false" => false, _ => parameters[i] };
            if (other is null && v is string s && s.ToLowerInvariant() == "null")
                v = null;
            values[i - 1] = v;
        }
        return Php.InArray(other, values, strict: other is bool || other is null);
    }

    private static bool OnlyDigits(object? value)
    {
        var text = Php.ToString(value);
        foreach (var c in text)
        {
            if (c is < '0' or > '9')
                return false;
        }
        return true;
    }

    private static bool ValueMatchesAnyParameter(object? value, string[] parameters)
    {
        if (value is ValidationArray)
            return false;
        var text = Php.ToString(value);
        foreach (var parameter in parameters)
        {
            if (text == parameter || (Php.IsNumericString(text) && Php.IsNumericString(parameter) && Php.LooseEquals(text, parameter)))
                return true;
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------ sizes

    private static BigNumber Number(string parameter) => BigNumber.Parse(RuleSyntax.PhpTrim(parameter));

    // try { BigNumber::of(getSize())->compare(...) } catch (MathException) { return false; }: the size, when it is a
    // number. The comparison runs at the call site, so no closure is allocated on each ValidateBuiltIn call (P4).
    private bool TrySize(string attribute, object? value, out BigNumber number)
    {
        string text;
        try
        {
            text = SizeOf(attribute, value);
        }
        catch (ExponentOutOfRangeException)
        {
            number = default;
            return false;
        }
        return BigNumber.TryParse(text, out number);
    }

    // The helpers below keep lambdas out of ValidateBuiltIn: a lambda that captures its parameters makes the compiler
    // allocate the closure on entry to the method, for every rule, whichever case runs (P4).
    private static bool AllKeysIn(ValidationArray array, string[] p)
    {
        foreach (var key in array.Keys)
        {
            if (!p.Contains(key))
                return false;
        }
        return true;
    }

    private static bool ContainsAll(ValidationArray array, string[] p)
    {
        foreach (var parameter in p)
        {
            if (!Php.InArray(parameter, array.Select(static i => i.Value), strict: false))
                return false;
        }
        return true;
    }

    private static bool ContainsAny(ValidationArray array, string[] p)
    {
        foreach (var parameter in p)
        {
            if (Php.InArray(parameter, array.Select(static i => i.Value), strict: false))
                return true;
        }
        return false;
    }

    private static bool HasAffix(string text, string[] p, bool suffix)
    {
        foreach (var s in p)
        {
            if (s.Length > 0 && (suffix ? text.EndsWith(s, StringComparison.Ordinal) : text.StartsWith(s, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static bool AllValuesIn(ValidationArray array, string[] p)
    {
        foreach (var item in array)
        {
            if (Array.IndexOf(p, Php.ToString(item.Value)) < 0)
                return false;
        }
        return true;
    }

    private bool TryCompareIntSize(string attribute, object? value, out long size)
    {
        if (value is string text && !HasNumericRule(attribute))
        {
            size = Php.MbStrlen(text);
            return true;
        }
        if (value is ValidationArray array && !HasNumericRule(attribute))
        {
            size = array.Count;
            return true;
        }
        if (value is long l && HasNumericRule(attribute))
        {
            size = l;
            return true;
        }
        size = 0;
        return false;
    }

    /// <summary>Laravel's <c>getSize</c>: the number, the item count, kilobytes, or the character count.</summary>
    private string SizeOf(string attribute, object? value)
    {
        if (Php.IsNumeric(value) && HasNumericRule(attribute))
            return EnsureExponentWithinAllowedRange(TrimNumber(value));
        return value switch
        {
            ValidationArray array => array.Count.ToString(CultureInfo.InvariantCulture),
            ValidationFile file => Php.FloatToString(file.Size / 1024.0),
            _ => Php.MbStrlen(Php.ToString(value)).ToString(CultureInfo.InvariantCulture),
        };
    }

    // For the :value replacement of gt/lt: getSize as PHP prints it.
    private string SizeAsString(string attribute, object? value)
    {
        try
        {
            return SizeOf(attribute, value);
        }
        catch (ExponentOutOfRangeException)
        {
            return Php.ToString(value);
        }
    }

    private static string TrimNumber(object? value) => value is string text ? RuleSyntax.PhpTrim(text) : Php.ToString(value);

    private sealed class ExponentOutOfRangeException : Exception;

    private static string EnsureExponentWithinAllowedRange(string value)
    {
        var e = value.IndexOfAny(['e', 'E']);
        if (e < 0 || !Php.IsNumericString(value))
            return value;
        if (int.TryParse(value.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var scale) && scale is <= 1000 and >= -1000)
            return value;
        throw new ExponentOutOfRangeException();
    }

    // validateGt/Gte/Lt/Lte.
    private bool CompareToOther(string attribute, object? value, string parameter, string rule, Func<int, bool> accept)
    {
        var compared = GetValue(parameter);
        if (Php.IsNumeric(GetValue(attribute)))
            (Rare.AddedNumericRules ??= new(StringComparer.Ordinal)).Add(rule);

        if (compared is null && Php.IsNumeric(value) && Php.IsNumericString(parameter))
            return TrySize(attribute, value, out var otherNumber) && accept(otherNumber.CompareTo(Number(parameter)));
        if (Php.IsNumericString(parameter))
            return false;
        if (HasNumericRule(attribute) && Php.IsNumeric(value) && Php.IsNumeric(compared))
        {
            try
            {
                return BigNumber.TryParse(EnsureExponentWithinAllowedRange(TrimNumber(value)), out var left) &&
                       BigNumber.TryParse(EnsureExponentWithinAllowedRange(TrimNumber(compared)), out var right) &&
                       accept(left.CompareTo(right));
            }
            catch (ExponentOutOfRangeException)
            {
                return false;
            }
        }
        if (!IsSameType(value, compared))
            return false;
        try
        {
            // getSize($value) <=> getSize($compared), compared as PHP compares the returned int or numeric string.
            var leftSize = SizeOf(attribute, value);
            var rightSize = SizeOf(attribute, compared);
            return accept(Php.CompareNumbers(leftSize, rightSize));
        }
        catch (ExponentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool IsSameType(object? a, object? b) => PhpType(a) == PhpType(b);

    private static string PhpType(object? value) => value switch
    {
        null => "NULL",
        bool => "boolean",
        long or int => "integer",
        double => "double",
        string => "string",
        ValidationArray => "array",
        _ => "object",
    };

    private bool ValidateMultipleOf(string attribute, object? value, string parameter)
    {
        if (!Php.IsNumeric(value) || !Php.IsNumericString(parameter))
            return false;
        try
        {
            if (!BigNumber.TryParse(EnsureExponentWithinAllowedRange(TrimNumber(value)), out var numerator) ||
                !BigNumber.TryParse(RuleSyntax.PhpTrim(parameter), out var denominator))
                return false;
            if (numerator.IsZero && denominator.IsZero)
                return false;
            if (numerator.IsZero)
                return true;
            if (denominator.IsZero)
                return false;
            return numerator.Remainder(denominator).IsZero;
        }
        catch (ExponentOutOfRangeException)
        {
            return false;
        }
    }

    // preg_match('/\A[a-zA-Z]+\z/u'), with digits ([a-zA-Z0-9]) and '_' and '-' when asked: one pass, no regex.
    private static bool OnlyAscii(string text, bool numbers, bool dash)
    {
        if (text.Length == 0)
            return false;
        foreach (var c in text)
        {
            if (!(char.IsAsciiLetter(c) || (numbers && char.IsAsciiDigit(c)) || (dash && c is '_' or '-')))
                return false;
        }
        return true;
    }

    private static bool ValidateDecimal(object? value, string[] p)
    {
        if (!Php.IsNumeric(value) || DecimalPlaces(Php.ToString(value)) is not { } decimals)
            return false;
        if (p.Length < 2)
            return decimals == Php.ToDouble(p[0]);
        return decimals >= Php.ToDouble(p[0]) && decimals <= Php.ToDouble(p[1]);
    }

    /// <summary>
    /// Laravel's <c>preg_match('/^[+-]?\d*\.?(\d*)$/', $value, $matches)</c> and <c>strlen($matches[1])</c>, as a
    /// linear scan (the regex backtracks quadratically on a long numeric string such as <c>111…1e1</c>): an optional
    /// sign, digits, an optional dot, digits, and the end of the text or a final newline (<c>$</c>). The digits after
    /// the dot are the decimal places; null when the text does not have that shape.
    /// </summary>
    internal static int? DecimalPlaces(string text)
    {
        var i = 0;
        if (i < text.Length && text[i] is '+' or '-')
            i++;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
            i++;
        var decimals = 0;
        if (i < text.Length && text[i] == '.')
        {
            var fraction = ++i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
                i++;
            decimals = i - fraction;
        }
        var atEnd = i == text.Length || (i == text.Length - 1 && text[i] == '\n');
        return atEnd ? decimals : null;
    }

    private static bool ValidateJson(object? value)
    {
        if (value is ValidationArray or null)
            return false;
        var text = Php.ToString(value);
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text), new System.Text.Json.JsonReaderOptions { MaxDepth = 512 });
            if (!reader.Read())
                return false;
            reader.Skip();
            return !reader.Read();
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------------------------------------ arrays

    private bool ValidateInArray(object? value, string other)
    {
        // Built once per run and parameter (Laravel rebuilds it per attribute): in_array over n items is then O(1)
        // per item instead of O(n). A removal from the data (exclude_*) drops the cache.
        var inArrayValues = Rare.InArrayValues ??= new(StringComparer.Ordinal);
        if (!inArrayValues.TryGetValue(other, out var index))
        {
            var explicitPath = WildcardData.LeadingExplicitAttributePath(other);
            var attributeData = WildcardData.ExtractDataFromPath(explicitPath, _data);
            var values = attributeData is ValidationArray array
                ? Arr.Dot(array).Where(pair => Arr.StrIs(other, pair.Key)).ToList()
                : null;
            index = values is null ? null : new ValueIndex(values, ValueComparison.Loose);
            inArrayValues[other] = index;
        }
        return index is not null && index.Contains(value);
    }

    private bool ValidateDistinct(string attribute, object? value, string[] p)
    {
        var comparison = p.Contains("ignore_case") ? ValueComparison.IgnoreCase
            : p.Contains("strict") ? ValueComparison.Strict
            : ValueComparison.Loose;
        var primary = GetPrimaryAttribute(attribute);
        var cacheKey = primary + "\0" + comparison.ToString();
        var distinctValues = Rare.DistinctValues ??= new(StringComparer.Ordinal);
        if (!distinctValues.TryGetValue(cacheKey, out var index))
        {
            var attributeData = WildcardData.ExtractDataFromPath(WildcardData.LeadingExplicitAttributePath(primary), _data);
            var values = attributeData is ValidationArray array
                ? Arr.Dot(array).Where(pair => WildcardKey.Matches(primary, pair.Key, emptySegment: true)).ToList()
                : [];
            distinctValues[cacheKey] = index = new ValueIndex(values, comparison);
        }
        return !index.Contains(value, skipKey: attribute);
    }

    // ------------------------------------------------------------------------------------------------- dates

    private bool CompareDates(string attribute, object? value, string[] p, string op)
    {
        if (value is not (string or DateTimeOffset or DateTime) && !Php.IsNumeric(value))
            return false;
        if (GetRule(attribute, "DateFormat") is { } formatRule)
            return CheckDateTimeOrder(formatRule.Parameters[0], value, p[0], op);
        var date = GetDateTimestamp(p[0]) ?? GetDateTimestamp(GetValue(p[0]));
        var first = GetDateTimestamp(value);
        return Compare(first, date, op);
    }

    // PHP's comparison of two timestamps (int or null): null against an int compares both as booleans.
    private static bool Compare(long? first, long? second, string op)
    {
        int c;
        if (first is null || second is null)
            c = (first is { } a && a != 0 ? 1 : 0).CompareTo(second is { } b && b != 0 ? 1 : 0);
        else
            c = first.Value.CompareTo(second.Value);
        return op switch { "<" => c < 0, ">" => c > 0, "<=" => c <= 0, ">=" => c >= 0, _ => c == 0 };
    }

    private static long? GetDateTimestamp(object? value)
    {
        if (value is null)
            return null;
        return GetDateTime(value)?.ToUnixTimeSeconds();
    }

    /// <summary>
    /// Laravel's <c>getDateTime</c> (<c>Date::parse</c>, Carbon 3): a string starting with <c>@</c> and any number that
    /// is not a string of 1 to 14 digits are Unix timestamps; anything else goes through PHP's date parser.
    /// </summary>
    private static DateTimeOffset? GetDateTime(object? value)
    {
        switch (value)
        {
            case DateTimeOffset offset:
                return offset;
            case DateTime dateTime:
                return new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc));
            case string text when text.StartsWith('@'):
                return FromTimestamp(text[1..]);
            case string text when Php.IsNumericString(text) && !IsShortDigitString(text):
                return FromTimestamp(text);
            case string text:
                return PhpDate.Parse(text, DateTimeOffset.UtcNow);
            case long or int or double:
                return FromTimestamp(value);
            default:
                return null;
        }

        static bool IsShortDigitString(string text) => text.Length is >= 1 and <= 14 && text.All(char.IsAsciiDigit);
    }

    // Carbon::createFromTimestampUTC: whole and fractional seconds.
    private static DateTimeOffset? FromTimestamp(object? value)
    {
        if (!Php.IsNumeric(value))
            return null;
        var seconds = Php.ToDouble(value);
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || Math.Abs(seconds) > 253402300799d)
            return null;
        var whole = Math.Floor(seconds);
        return DateTimeOffset.FromUnixTimeSeconds((long)whole).AddTicks((long)Math.Round((seconds - whole) * 1_000_000) * 10);
    }

    private bool CheckDateTimeOrder(string format, object? first, string second, string op)
    {
        var firstDate = GetDateTimeWithOptionalFormat(format, first);
        var secondFormat = GetRule(second, "DateFormat")?.Parameters[0] ?? format;
        var secondDate = GetDateTimeWithOptionalFormat(secondFormat, second);
        if (secondDate is null)
        {
            var secondValue = GetValue(second);
            if (secondValue is null)
                return true;
            secondDate = GetDateTimeWithOptionalFormat(secondFormat, secondValue);
        }
        if (firstDate is null || secondDate is null)
            return false;
        var c = firstDate.Value.CompareTo(secondDate.Value);
        return op switch { "<" => c < 0, ">" => c > 0, "<=" => c <= 0, ">=" => c >= 0, _ => c == 0 };
    }

    private static DateTimeOffset? GetDateTimeWithOptionalFormat(string format, object? value)
    {
        if ((value is string || Php.IsNumeric(value)) && PhpDate.CreateFromFormat("!" + format, Php.ToString(value)) is { } date)
            return date;
        return GetDateTime(value);
    }

    private static bool ValidateDateFormat(object? value, string[] formats)
    {
        if (value is not string && !Php.IsNumeric(value))
            return false;
        var text = Php.ToString(value);
        foreach (var format in formats)
        {
            if (PhpDate.CreateFromFormat("!" + format, text, out var zone) is { } date && Php.LooseEquals(PhpDate.Format(format, date, zone), text))
                return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------------------------------- files

    private static bool ShouldBlockPhpUpload(ValidationFile file, string[] parameters)
    {
        if (parameters.Contains("php"))
            return false;
        var extension = file.ClientExtension.Trim().ToLowerInvariant();
        return extension is "php" or "php3" or "php4" or "php5" or "php7" or "php8" or "phtml" or "phar";
    }

    private static bool ValidateMimes(object? value, string[] parameters)
    {
        if (value is not ValidationFile { IsValid: true } file || ShouldBlockPhpUpload(file, parameters))
            return false;
        var allowed = parameters.ToList();
        if (allowed.Contains("jpg") || allowed.Contains("jpeg"))
        {
            allowed.Add("jpg");
            allowed.Add("jpeg");
        }
        return file.Path.Length > 0 && file.GuessExtension() is { } guessed && allowed.Contains(guessed);
    }

    private bool ValidateDimensions(string attribute, object? value, string[] p)
    {
        if (value is not ValidationFile { IsValid: true } file)
            return false;
        if (file.MimeType is "image/svg+xml" or "image/svg")
            return AllowsSvgForDimensions(attribute);
        if (file.Dimensions() is not { } dimensions)
            return false;
        var (width, height) = dimensions;
        var named = ParseNamedParameters(p);
        string? Get(string key) => named.TryGetValue(key, out var v) ? v : null;
        double D(string? text) => Php.ToDouble(text);
        if ((Get("width") is { } w && D(w) != width) ||
            (Get("min_width") is { } minW && D(minW) > width) ||
            (Get("max_width") is { } maxW && D(maxW) < width) ||
            (Get("height") is { } h && D(h) != height) ||
            (Get("min_height") is { } minH && D(minH) > height) ||
            (Get("max_height") is { } maxH && D(maxH) < height))
            return false;
        if (Get("ratio") is { } ratio)
        {
            var (numerator, denominator) = ParseRatio(ratio);
            var precision = 1.0 / (Math.Max((width + height) / 2.0, height) + 1);
            if (Math.Abs(numerator / denominator - (double)width / height) > precision)
                return false;
        }
        if (Get("min_ratio") is { } minRatio)
        {
            var (numerator, denominator) = ParseRatio(minRatio);
            if ((double)width / height > numerator / denominator)
                return false;
        }
        if (Get("max_ratio") is { } maxRatio)
        {
            var (numerator, denominator) = ParseRatio(maxRatio);
            if ((double)width / height < numerator / denominator)
                return false;
        }
        return true;
    }

    // sscanf($ratio, '%f/%d') with array_filter and [1, 1] defaults.
    private static (double, double) ParseRatio(string ratio)
    {
        var match = Regex.Match(ratio, @"^\s*([+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?)(?:/([+-]?\d+))?");
        var numerator = match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n != 0 ? n : 1;
        var denominator = match.Success && match.Groups[2].Success && double.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d != 0 ? d : 1;
        return (numerator, denominator);
    }

    private bool AllowsSvgForDimensions(string attribute)
    {
        if (GetRule(attribute, "Image")?.Parameters.Contains("allow_svg") == true)
            return true;
        if (GetRule(attribute, "Mimes")?.Parameters.Any(static m => m.ToLowerInvariant() == "svg") == true)
            return true;
        return GetRule(attribute, "Mimetypes")?.Parameters.Any(static m => m.ToLowerInvariant() is "image/svg+xml" or "image/svg") == true;
    }

    private static Dictionary<string, string?> ParseNamedParameters(string[] parameters)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in parameters)
        {
            var equals = item.IndexOf('=');
            if (equals < 0)
                result[item] = null;
            else
                result[item[..equals]] = item[(equals + 1)..];
        }
        return result;
    }

    private static bool ValidateEncoding(object? value, string encoding)
    {
        byte[] bytes = value switch
        {
            ValidationFile file => file.ReadAllBytes(),
            string text => System.Text.Encoding.UTF8.GetBytes(text),
            _ => System.Text.Encoding.UTF8.GetBytes(Php.ToString(value)),
        };
        return EncodingCheck.IsValid(bytes, encoding);
    }

    // ------------------------------------------------------------------------------------------------ network

    private static bool ValidateActiveUrl(object? value)
    {
        if (value is not string url || UrlValidation.ParseHost(url) is not { Length: > 0 } host)
            return false;
        try
        {
            return System.Net.Dns.GetHostAddresses(host).Length > 0;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            return false;
        }
    }

    // ----------------------------------------------------------------------------------------------- database

    private IPresenceVerifier GetPresenceVerifier()
        => _rare?.PresenceVerifier ?? GetService<IPresenceVerifier>() ?? throw new InvalidOperationException("Presence verifier has not been set.");

    private static (string? Connection, string Table) ParseTable(string table)
    {
        var dot = table.IndexOf('.');
        return dot < 0 ? (null, table) : (table[..dot], table[(dot + 1)..]);
    }

    private string GetQueryColumn(string[] parameters, string attribute)
        => parameters.Length > 1 && parameters[1] != "NULL" ? parameters[1] : GuessColumnForQuery(attribute);

    private string GuessColumnForQuery(string attribute)
    {
        if (IsImplicitAttribute(attribute))
        {
            var last = attribute.Split('.')[^1];
            if (!Php.IsNumericString(last))
                return last;
        }
        return attribute;
    }

    private static List<PresenceCondition> GetExtraConditions(IEnumerable<string> segments)
    {
        var list = segments.ToList();
        var extra = new List<PresenceCondition>();
        for (var i = 0; i + 1 < list.Count; i += 2)
            extra.Add(ToCondition(list[i], list[i + 1]));
        return extra;
    }

    // DatabasePresenceVerifier::addWhere: NULL, NOT_NULL, !value, value.
    private static PresenceCondition ToCondition(string column, string value) => value switch
    {
        "NULL" => new(column, PresenceOperator.Null, null),
        "NOT_NULL" => new(column, PresenceOperator.NotNull, null),
        _ when value.StartsWith('!') => new(column, PresenceOperator.NotEqual, value[1..]),
        _ => new(column, PresenceOperator.Equal, value),
    };

    private bool ValidateExists(string attribute, object? value, string[] p)
    {
        var (connection, table) = ParseTable(p[0]);
        var column = GetQueryColumn(p, attribute);
        var extra = _currentRule?.Object is ExistsRule exists ? exists.Conditions : GetExtraConditions(p.Skip(2));
        var verifier = GetPresenceVerifier();
        if (value is ValidationArray array)
        {
            // count(array_unique($value)): string comparison, with a set instead of a pairwise scan.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unique = new List<object?>();
            foreach (var (_, item) in array)
            {
                if (seen.Add(Php.ToString(item)))
                    unique.Add(item);
            }
            if (unique.Count == 0)
                return true;
            return verifier.GetMultiCount(connection, EntityTable(table), column, unique, extra) >= unique.Count;
        }
        return verifier.GetCount(connection, EntityTable(table), column, value, null, null, extra) >= 1;
    }

    private bool ValidateUnique(string attribute, object? value, string[] p)
    {
        var (connection, table) = ParseTable(p[0]);
        var column = GetQueryColumn(p, attribute);
        object? id = null;
        string? idColumn = null;
        List<PresenceCondition> extra;
        if (_currentRule?.Object is UniqueRule unique)
        {
            id = unique.IgnoreId;
            idColumn = unique.IdColumn;
            extra = unique.Conditions;
        }
        else
        {
            if (p.Length > 2)
            {
                idColumn = p.Length > 3 ? p[3] : "id";
                id = PrepareUniqueId(p[2]);
                if (id is string text)
                    id = text.Replace("\\", string.Empty, StringComparison.Ordinal);
            }
            extra = p.Length > 4 ? GetExtraConditions(p.Skip(4)) : [];
        }
        // Builder::where binds flattenValue($value): the first scalar of a flattened array (head() of an empty one is
        // false), never the array itself.
        if (value is ValidationArray array)
            value = FirstFlattened(array);
        return GetPresenceVerifier().GetCount(connection, EntityTable(table), column, value, id, idColumn, extra) == 0;
    }

    // head(Arr::flatten($array)): the first scalar, depth first, or false when there is none.
    private static object? FirstFlattened(ValidationArray array) => TryFirstLeaf(array, out var leaf) ? leaf : false;

    private static bool TryFirstLeaf(ValidationArray array, out object? leaf)
    {
        foreach (var (_, item) in array)
        {
            if (item is ValidationArray nested)
            {
                if (TryFirstLeaf(nested, out leaf))
                    return true;
                continue;
            }
            leaf = item;
            return true;
        }
        leaf = null;
        return false;
    }

    private string EntityTable(string table) => table;

    private object? PrepareUniqueId(string id)
    {
        object? result = id;
        // preg_match('/\[(.*)\]/', $id, $matches): from the first '[' to the last ']' on the same line.
        for (var open = id.IndexOf('['); open >= 0; open = id.IndexOf('[', open + 1))
        {
            var lineEnd = id.IndexOf('\n', open);
            var close = id.LastIndexOf(']', lineEnd < 0 ? id.Length - 1 : lineEnd);
            if (close > open)
            {
                result = GetValue(id[(open + 1)..close]);
                break;
            }
        }
        if (result is string text && text.ToLowerInvariant() == "null")
            return null;
        if (Php.FilterInt(result))
            return long.Parse(RuleSyntax.PhpTrim(Php.ToString(result)), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return result;
    }
}
