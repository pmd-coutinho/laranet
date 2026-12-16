// Ported from EmailValidator (egulias/email-validator), MIT License, Copyright (c) 2013-2023 Eduardo Gulias Davis.
// The FILTER_VALIDATE_EMAIL patterns are copied from PHP's ext/filter/logical_filters.c, where they carry this notice:
//   Copyright © Michael Rushton 2009-10
//   http://squiloople.com/
//   Feel free to use and redistribute this code. But please keep this copyright notice.
// See THIRD-PARTY-NOTICES.md.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// Laravel's <c>validateEmail</c>: the byte-length and line-break checks, then each requested validation of
/// egulias/email-validator 4 (RFC, strict), PHP's <c>FILTER_VALIDATE_EMAIL</c> (filter, filter_unicode), a DNS
/// check and a spoof check, all of which must pass.
/// </summary>
internal static class EmailValidation
{
    internal static bool IsValid(string email, string[] parameters, Validator validator)
    {
        _ = validator;
        if (Encoding.UTF8.GetByteCount(email) > 254 || email.IndexOfAny(['\r', '\n']) >= 0)
            return false;

        var modes = parameters.Distinct(StringComparer.Ordinal).ToList();
        if (modes.Count == 0)
            modes.Add("rfc");

        var result = true;
        foreach (var mode in modes)
        {
            var passed = mode switch
            {
                "strict" => EguliasParser.Validate(email, out var warnings) && warnings == 0,
                "dns" => DnsCheck(email),
                "spoof" => !SpoofCheck.IsSuspicious(email),
                "filter" => FilterEmail(email, unicode: false),
                "filter_unicode" => FilterEmail(email, unicode: true),
                _ => EguliasParser.Validate(email, out _),
            };
            result = result && passed;
        }
        return result;
    }

    // --------------------------------------------------------------------------------- FILTER_VALIDATE_EMAIL

    // PHP 8.4 ext/filter/logical_filters.c, regexp0 (ASCII, /iD) and regexp1 (unicode, /iDu), copied verbatim.
    private const string FilterPattern =
        @"^(?!(?:(?:\x22?\x5C[\x00-\x7E]\x22?)|(?:\x22?[^\x5C\x22]\x22?)){255,})(?!(?:(?:\x22?\x5C[\x00-\x7E]\x22?)|(?:\x22?[^\x5C\x22]\x22?)){65,}@)(?:(?:[\x21\x23-\x27\x2A\x2B\x2D\x2F-\x39\x3D\x3F\x5E-\x7E]+)|(?:\x22(?:[\x01-\x08\x0B\x0C\x0E-\x1F\x21\x23-\x5B\x5D-\x7F]|(?:\x5C[\x00-\x7F]))*\x22))(?:\.(?:(?:[\x21\x23-\x27\x2A\x2B\x2D\x2F-\x39\x3D\x3F\x5E-\x7E]+)|(?:\x22(?:[\x01-\x08\x0B\x0C\x0E-\x1F\x21\x23-\x5B\x5D-\x7F]|(?:\x5C[\x00-\x7F]))*\x22)))*@(?:(?:(?!.*[^.]{64,})(?:(?:(?:xn--)?[a-z0-9]+(?:-+[a-z0-9]+)*\.){1,126}){1,}(?:(?:[a-z][a-z0-9]*)|(?:(?:xn--)[a-z0-9]+))(?:-+[a-z0-9]+)*)|(?:\[(?:(?:IPv6:(?:(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){7})|(?:(?!(?:.*[a-f0-9][:\]]){7,})(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,5})?::(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,5})?)))|(?:(?:IPv6:(?:(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){5}:)|(?:(?!(?:.*[a-f0-9]:){5,})(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,3})?::(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,3}:)?)))?(?:(?:25[0-5])|(?:2[0-4][0-9])|(?:1[0-9]{2})|(?:[1-9]?[0-9]))(?:\.(?:(?:25[0-5])|(?:2[0-4][0-9])|(?:1[0-9]{2})|(?:[1-9]?[0-9]))){3}))\]))\z";

    private const string FilterUnicodePattern =
        @"^(?!(?:(?:\x22?\x5C[\x00-\x7E]\x22?)|(?:\x22?[^\x5C\x22]\x22?)){255,})(?!(?:(?:\x22?\x5C[\x00-\x7E]\x22?)|(?:\x22?[^\x5C\x22]\x22?)){65,}@)(?:(?:[\x21\x23-\x27\x2A\x2B\x2D\x2F-\x39\x3D\x3F\x5E-\x7E\p{L}\p{N}]+)|(?:\x22(?:[\x01-\x08\x0B\x0C\x0E-\x1F\x21\x23-\x5B\x5D-\x7F\p{L}\p{N}]|(?:\x5C[\x00-\x7F]))*\x22))(?:\.(?:(?:[\x21\x23-\x27\x2A\x2B\x2D\x2F-\x39\x3D\x3F\x5E-\x7E\p{L}\p{N}]+)|(?:\x22(?:[\x01-\x08\x0B\x0C\x0E-\x1F\x21\x23-\x5B\x5D-\x7F\p{L}\p{N}]|(?:\x5C[\x00-\x7F]))*\x22)))*@(?:(?:(?!.*[^.]{64,})(?:(?:(?:xn--)?[a-z0-9]+(?:-+[a-z0-9]+)*\.){1,126}){1,}(?:(?:[a-z][a-z0-9]*)|(?:(?:xn--)[a-z0-9]+))(?:-+[a-z0-9]+)*)|(?:\[(?:(?:IPv6:(?:(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){7})|(?:(?!(?:.*[a-f0-9][:\]]){7,})(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,5})?::(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,5})?)))|(?:(?:IPv6:(?:(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){5}:)|(?:(?!(?:.*[a-f0-9]:){5,})(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,3})?::(?:[a-f0-9]{1,4}(?::[a-f0-9]{1,4}){0,3}:)?)))?(?:(?:25[0-5])|(?:2[0-4][0-9])|(?:1[0-9]{2})|(?:[1-9]?[0-9]))(?:\.(?:(?:25[0-5])|(?:2[0-4][0-9])|(?:1[0-9]{2})|(?:[1-9]?[0-9]))){3}))\]))\z";

    private static readonly Regex Filter = new(FilterPattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static readonly Regex FilterUnicode = new(FilterUnicodePattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    internal static bool FilterEmail(string email, bool unicode)
    {
        // php_filter_validate_email: more than 320 bytes fails before the regex.
        if (Encoding.UTF8.GetByteCount(email) > 320)
            return false;
        if (!unicode)
        {
            // The ASCII pattern runs on bytes: a non-ASCII byte cannot match any of its character classes outside
            // the length look-aheads, so any non-ASCII character fails.
            foreach (var c in email)
            {
                if (c > 0x7F)
                    return false;
            }
        }
        // PCRE's "." does not match "\n" without /s, but "\n" is already rejected by Laravel before this runs.
        return (unicode ? FilterUnicode : Filter).IsMatch(email);
    }

    // ------------------------------------------------------------------------------------------------------ DNS

    private static readonly string[] ReservedTopLevelNames =
        ["test", "example", "invalid", "localhost", "local", "intranet", "internal", "private", "corp", "home", "lan"];

    /// <summary>
    /// egulias DNSCheckValidation: rejects local and reserved domains, then looks the domain up. .NET has no MX lookup,
    /// so a domain passes when it resolves to an address (a documented difference: MX-only domains fail, and
    /// "null MX" domains with an address pass).
    /// </summary>
    private static bool DnsCheck(string email)
    {
        var at = email.LastIndexOf('@');
        var host = at >= 0 ? email[(at + 1)..] : email;
        var parts = host.Split('.');
        if (parts.Length <= 1 || ReservedTopLevelNames.Contains(parts[^1], StringComparer.Ordinal))
            return false;
        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(host).TrimEnd('.');
        }
        catch (ArgumentException)
        {
            return false;
        }
        var labels = ascii.Split('.').ToList();
        var candidate = labels[^1];
        labels.RemoveAt(labels.Count - 1);
        while (labels.Count > 0)
        {
            candidate = labels[^1] + "." + candidate;
            labels.RemoveAt(labels.Count - 1);
            try
            {
                if (System.Net.Dns.GetHostAddresses(candidate).Length > 0)
                    return true;
            }
            catch (System.Net.Sockets.SocketException)
            {
            }
        }
        return false;
    }
}

/// <summary>
/// A line-by-line port of egulias/email-validator 4's lexer and parser (EmailLexer, EmailParser, LocalPart,
/// DomainPart, DomainLiteral, Comment, DoubleQuote, FoldingWhiteSpace), which Laravel's default <c>email</c> rule
/// (<c>RFCValidation</c>) and <c>email:strict</c> (<c>NoRFCWarningsValidation</c>) use. Results are a pass/fail and
/// the number of warnings: strict fails on any warning.
/// </summary>
internal sealed class EguliasParser
{
    // Token types: the ASCII code, or the lexer's named constants.
    private const int SEmpty = -1, CNul = 0, SHtab = 9, SLf = 10, SCr = 13, SSp = 32, SDquote = 34, SOpenParenthesis = 40,
        SCloseParenthesis = 41, SHyphen = 45, SDot = 46, SSlash = 47, SColon = 58, SSemicolon = 59, SLowerThan = 60,
        SGreaterThan = 62, SAt = 64, SOpenBracket = 91, SBackslash = 92, SCloseBracket = 93, CDel = 127, Generic = 300,
        SIpv6Tag = 301, Invalid = 302, Crlf = 1310, SDoubleColon = 5858;

    private static readonly Dictionary<string, int> CharValue = new(StringComparer.Ordinal)
    {
        ["{"] = 123, ["}"] = 125, ["("] = 40, [")"] = 41, ["<"] = 60, [">"] = 62, ["["] = 91, ["]"] = 93, [":"] = 58,
        [";"] = 59, ["@"] = 64, ["\\"] = 92, ["/"] = 47, [","] = 44, ["."] = 46, ["'"] = 39, ["`"] = 96, ["\""] = 34,
        ["-"] = 45, ["::"] = SDoubleColon, [" "] = 32, ["\t"] = 9, ["\r"] = 13, ["\n"] = 10, ["\r\n"] = Crlf,
        ["IPv6"] = SIpv6Tag, [""] = SEmpty, ["\\0"] = CNul, ["*"] = 42, ["!"] = 33, ["&"] = 38, ["^"] = 94, ["$"] = 36,
        ["%"] = 37, ["~"] = 126, ["|"] = 124, ["_"] = 95, ["="] = 61, ["+"] = 43, ["¿"] = 168, ["?"] = 63,
        ["#"] = 35, ["¡"] = 173,
    };

    private sealed record Token(string Value, int Type)
    {
        public bool IsA(int type) => Type == type;
    }

    private static readonly Token NullToken = new(string.Empty, SEmpty);

    // ------------------------------------------------------------------------------------------------ the lexer

    private sealed class Lexer
    {
        private readonly List<Token> _tokens;
        private int _position;
        public Token? Lookahead;
        private Token? _token;
        public Token Previous = NullToken;
        public Token Current = NullToken;
        public readonly bool HasInvalidTokens;
        private bool _hasToRecord;
        private StringBuilder _accumulator = new();

        public Lexer(string input)
        {
            _tokens = Scan(input, out HasInvalidTokens);
        }

        private Lexer(Lexer other)
        {
            _tokens = other._tokens;
            _position = other._position;
            Lookahead = other.Lookahead;
            _token = other._token;
            Previous = other.Previous;
            Current = other.Current;
            HasInvalidTokens = other.HasInvalidTokens;
            _hasToRecord = other._hasToRecord;
            _accumulator = new StringBuilder(other._accumulator.ToString());
        }

        public Lexer Clone() => new(this);

        public bool MoveNext()
        {
            if (_hasToRecord && ReferenceEquals(Previous, NullToken))
                _accumulator.Append(Current.Value);
            Previous = Current;
            Lookahead ??= NullToken;
            _token = Lookahead;
            Lookahead = _position < _tokens.Count ? _tokens[_position++] : null;
            Current = _token ?? NullToken;
            if (_hasToRecord)
                _accumulator.Append(Current.Value);
            return Lookahead is not null;
        }

        public bool IsNextToken(int type) => Lookahead is not null && Lookahead.IsA(type);

        public bool IsNextTokenAny(params int[] types) => Lookahead is not null && Array.IndexOf(types, Lookahead.Type) >= 0;

        /// <summary><c>find</c>: whether a token of the type is at or after the look-ahead.</summary>
        public bool Find(int type)
        {
            if (Lookahead is null)
                return false;
            if (Lookahead.IsA(type))
                return true;
            for (var i = _position; i < _tokens.Count; i++)
            {
                if (_tokens[i].IsA(type))
                    return true;
            }
            return false;
        }

        public string AccumulatedValues => _accumulator.ToString();

        public void StartRecording() => _hasToRecord = true;

        public void StopRecording() => _hasToRecord = false;

        public void ClearRecorded() => _accumulator = new StringBuilder();

        // /([a-zA-Z]+[46]?)|([^\x00-\x7F])|([0-9]+)|(\r\n)|(::)|(\s+?)|(.)|[\xA0-\xff]+/iu split with captures.
        private static List<Token> Scan(string input, out bool hasInvalid)
        {
            hasInvalid = false;
            var tokens = new List<Token>();
            var i = 0;
            while (i < input.Length)
            {
                var c = input[i];
                int length;
                if (IsAsciiLetter(c))
                {
                    length = 1;
                    while (i + length < input.Length && IsAsciiLetter(input[i + length]))
                        length++;
                    if (i + length < input.Length && input[i + length] is '4' or '6')
                        length++;
                }
                else if (c > 0x7F)
                {
                    length = char.IsHighSurrogate(c) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]) ? 2 : 1;
                }
                else if (c is >= '0' and <= '9')
                {
                    length = 1;
                    while (i + length < input.Length && input[i + length] is >= '0' and <= '9')
                        length++;
                }
                else if (c == '\r' && i + 1 < input.Length && input[i + 1] == '\n')
                {
                    length = 2;
                }
                else if (c == ':' && i + 1 < input.Length && input[i + 1] == ':')
                {
                    length = 2;
                }
                else
                {
                    length = 1;
                }

                var value = input.Substring(i, length);
                tokens.Add(new Token(value, TypeOf(value, ref hasInvalid)));
                i += length;
            }
            return tokens;
        }

        private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

        private static int TypeOf(string value, ref bool hasInvalid)
        {
            if (CharValue.TryGetValue(value, out var type))
                return type;
            if (value == "\0")
                return CNul;
            // isInvalidChar: !preg_match('/[^\p{S}\p{C}\p{Cc}]+/iu') - every character a symbol or "other".
            var allInvalid = true;
            for (var i = 0; i < value.Length; i += char.IsSurrogatePair(value, i) ? 2 : 1)
            {
                var category = CharUnicodeInfo.GetUnicodeCategory(value, i);
                if (category is not (UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol
                    or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol or UnicodeCategory.Control
                    or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                    or UnicodeCategory.Surrogate))
                {
                    allInvalid = false;
                    break;
                }
            }
            if (allInvalid)
            {
                hasInvalid = true;
                return Invalid;
            }
            return Generic;
        }
    }

    // ----------------------------------------------------------------------------------------------- the parser

    private readonly Lexer _lexer;
    private readonly HashSet<int> _warnings = [];

    private EguliasParser(Lexer lexer) => _lexer = lexer;

    /// <summary>RFCValidation::isValid. <paramref name="warnings"/> counts distinct warning codes.</summary>
    internal static bool Validate(string email, out int warnings)
    {
        var parser = new EguliasParser(new Lexer(email));
        var valid = parser.Parse(email);
        warnings = parser._warnings.Count;
        return valid;
    }

    private bool Parse(string email)
    {
        if (_lexer.HasInvalidTokens)
            return false;

        // preLeftParsing: hasAtToken.
        _lexer.MoveNext();
        _lexer.MoveNext();
        if (_lexer.Current.IsA(SAt))
            return false;

        if (!ParseLocalPart(out var localPart))
            return false;
        if (!ParseDomainPart(out var domainPart))
            return false;

        if (Encoding.UTF8.GetByteCount(localPart + "@" + domainPart) > 254)
            _warnings.Add(66); // EmailTooLong
        _ = email;
        return true;
    }

    // ------------------------------------------------------------------------------------------------ local part

    private bool ParseLocalPart(out string localPart)
    {
        localPart = string.Empty;
        _lexer.ClearRecorded();
        _lexer.StartRecording();

        while (!_lexer.Current.IsA(SAt) && !_lexer.Current.IsA(SEmpty))
        {
            if (_lexer.Current.IsA(SDot) && _lexer.Previous.IsA(SEmpty))
                return false; // DotAtStart

            if (_lexer.Current.IsA(SDquote) && !ParseDoubleQuote())
                return false;

            if ((_lexer.Current.IsA(SOpenParenthesis) || _lexer.Current.IsA(SCloseParenthesis)) && !ParseComments(local: true))
                return false;

            if (_lexer.Current.IsA(SDot) && _lexer.IsNextToken(SDot))
                return false; // ConsecutiveDot

            if (_lexer.Current.IsA(SDot) && _lexer.IsNextToken(SAt))
                return false; // DotAtEnd

            // validateEscaping
            if (_lexer.Current.IsA(SBackslash) && _lexer.IsNextToken(Generic))
                return false;

            // validateTokens
            if (_lexer.Current.Type is 44 or SCloseBracket or SOpenBracket or SGreaterThan or SLowerThan or SColon
                or SSemicolon or Invalid)
                return false;

            // parseLocalFWS: warnings are kept only when it passes.
            var fws = new HashSet<int>();
            if (!ParseFws(fws))
                return false;
            _warnings.UnionWith(fws);

            _lexer.MoveNext();
        }

        _lexer.StopRecording();
        localPart = _lexer.AccumulatedValues.TrimEnd('@');
        if (Encoding.UTF8.GetByteCount(localPart) > 64)
            _warnings.Add(64); // LocalTooLong
        return true;
    }

    private bool ParseDoubleQuote()
    {
        if (!CheckDquote())
            return false;

        _lexer.MoveNext();
        var setSpecialsWarning = true;
        while (!_lexer.Current.IsA(SDquote) && !_lexer.Current.IsA(SEmpty))
        {
            if (_lexer.Current.Type is SCr or SHtab or SLf && setSpecialsWarning)
            {
                _warnings.Add(18); // CFWSWithFWS
                setSpecialsWarning = false;
            }
            if (_lexer.Current.IsA(SBackslash) && _lexer.IsNextToken(SDquote))
                _lexer.MoveNext();
            _lexer.MoveNext();
            if (!Escaped() && _lexer.Current.Type is CNul or SHtab or SCr or SLf)
                return false;
        }

        var previous = _lexer.Previous;
        if (previous.IsA(SBackslash) && !CheckDquote())
            return false;

        if (!_lexer.IsNextToken(SAt) && !previous.IsA(SBackslash))
            return false;
        return true;
    }

    private bool CheckDquote()
    {
        var previous = _lexer.Previous;
        if (_lexer.IsNextToken(Generic) && previous.IsA(Generic))
            return false;
        if (!_lexer.Find(SDquote))
            return false; // UnclosedQuotedString
        _warnings.Add(11); // QuotedString
        return true;
    }

    private bool ParseComments(bool local)
    {
        var openedParenthesis = 0;
        if (_lexer.Current.IsA(SOpenParenthesis))
        {
            openedParenthesis++;
            if (!_lexer.Find(SCloseParenthesis))
                return false; // UnclosedComment
        }
        if (_lexer.Current.IsA(SCloseParenthesis))
            return false; // UnOpenedComment

        _warnings.Add(17); // Comment
        var moreTokens = true;
        while (ExitCondition(local, openedParenthesis) && moreTokens)
        {
            if (_lexer.IsNextToken(SOpenParenthesis))
                openedParenthesis++;
            // warnEscaping
            if (_lexer.Current.IsA(SBackslash) && _lexer.IsNextTokenAny(SSp, SHtab, CDel))
                _warnings.Add(36); // QuotedPart
            if (_lexer.IsNextToken(SCloseParenthesis))
                openedParenthesis--;
            moreTokens = _lexer.MoveNext();
        }

        if (openedParenthesis >= 1 || openedParenthesis < 0)
            return false;

        if (local)
        {
            if (!_lexer.IsNextToken(SAt))
                return false;
            _warnings.Add(49); // CFWSNearAt
            return true;
        }
        return _lexer.IsNextToken(SDot);
    }

    private bool ExitCondition(bool local, int openedParenthesis) =>
        local ? !_lexer.IsNextToken(SAt) : !(openedParenthesis == 0 && _lexer.IsNextToken(SDot));

    private bool Escaped() => _lexer.Previous.IsA(SBackslash) && !_lexer.Current.IsA(Generic);

    private bool ParseFws(HashSet<int> warnings)
    {
        if (Escaped() || _lexer.Current.Type is not (SSp or SHtab or SCr or SLf or Crlf))
            return true;

        var previous = _lexer.Previous;
        if (_lexer.Current.IsA(Crlf) && !_lexer.IsNextTokenAny(SSp, SHtab))
            return false; // CRLFX2
        if (_lexer.Current.IsA(SCr))
            return false; // CRNoLF
        if (_lexer.IsNextToken(Generic) && !previous.IsA(SAt))
            return false; // AtextAfterCFWS
        if (_lexer.Current.IsA(SLf) || _lexer.Current.IsA(CNul))
            return false; // ExpectingCTEXT
        warnings.Add(_lexer.IsNextToken(SAt) || previous.IsA(SAt) ? 49 : 18);
        return true;
    }

    // ----------------------------------------------------------------------------------------------- domain part

    private string _label = string.Empty;

    private bool ParseDomainPart(out string domainPart)
    {
        domainPart = string.Empty;
        _lexer.ClearRecorded();
        _lexer.StartRecording();
        _lexer.MoveNext();

        // performDomainStartChecks
        if (_lexer.Current.IsA(SDot) || _lexer.Current.IsA(SHyphen))
            return false;
        if (_lexer.Current.IsA(SEmpty) || (_lexer.Current.IsA(SSp) && !_lexer.IsNextToken(Generic)))
            return false; // NoDomainPart
        if (_lexer.Current.IsA(SOpenParenthesis))
            _warnings.Add(37); // DeprecatedComment

        if (_lexer.Current.IsA(SAt))
            return false; // ConsecutiveAt

        if (!DoParseDomainPart())
            return false;

        // checkEndOfDomain
        var previous = _lexer.Previous;
        if (previous.IsA(SDot) || previous.IsA(SHyphen) || _lexer.Current.IsA(SSp))
            return false;

        _lexer.StopRecording();
        domainPart = _lexer.AccumulatedValues;
        return Encoding.UTF8.GetByteCount(domainPart) <= 253;
    }

    private bool DoParseDomainPart()
    {
        var tldMissing = true;
        var hasComments = false;
        do
        {
            var previous = _lexer.Previous;
            if (_lexer.Current.Type is SBackslash or SSlash)
                return false; // CharNotAllowed

            if (_lexer.Current.IsA(SOpenParenthesis) || _lexer.Current.IsA(SCloseParenthesis))
            {
                hasComments = true;
                if (!ParseComments(local: false))
                    return false;
            }

            if (_lexer.Current.IsA(SDot) && _lexer.IsNextToken(SDot))
                return false; // ConsecutiveDot

            if (_lexer.Current.IsA(SOpenBracket))
            {
                var literal = ParseDomainLiteral();
                if (tldMissing)
                    _warnings.Add(9); // TLD
                if (!literal)
                    return false;
                _lexer.MoveNext();
                return _lexer.Current.IsA(SEmpty);
            }

            if (!CheckLabelLength(false))
                return false;

            var fws = new HashSet<int>();
            var fwsValid = ParseFws(fws);
            _warnings.UnionWith(fws);
            if (!fwsValid)
                return false;

            if (_lexer.Current.IsA(SDot) && _lexer.IsNextToken(Generic))
                tldMissing = false;

            // checkDomainPartExceptions
            if (_lexer.Current.IsA(SOpenBracket) && previous.Type != SAt)
                return false;
            if (_lexer.Current.IsA(SHyphen) && _lexer.IsNextToken(SDot))
                return false;
            if (_lexer.Current.IsA(SBackslash) && _lexer.IsNextToken(Generic))
                return false;
            var validToken = _lexer.Current.Type is Generic or SHyphen or SDot
                || (hasComments && _lexer.Current.Type is SOpenParenthesis or SCloseParenthesis);
            if (!validToken)
                return false;

            _lexer.MoveNext();
        }
        while (!_lexer.Current.IsA(SEmpty));

        if (!CheckLabelLength(true))
            return false;
        if (tldMissing)
            _warnings.Add(9);
        return true;
    }

    private bool CheckLabelLength(bool isEndOfDomain)
    {
        if (_lexer.Current.IsA(SDot) || isEndOfDomain)
        {
            if (IsLabelTooLong(_label))
                return false;
            _label = string.Empty;
        }
        _label += _lexer.Current.Value;
        return true;
    }

    private static bool IsLabelTooLong(string label)
    {
        if (label.Any(static c => c > 0x7F))
        {
            // idn_to_ascii(..., UTS46) with IDNA_ERROR_LABEL_TOO_LONG: a label over 63 octets once encoded.
            try
            {
                var ascii = new IdnMapping { UseStd3AsciiRules = false }.GetAscii(label.TrimStart('.'));
                return ascii.Split('.').Any(static l => l.Length > 63);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        return Encoding.UTF8.GetByteCount(label) > 63;
    }

    private bool ParseDomainLiteral()
    {
        if (!_lexer.Find(SCloseBracket))
            return false; // ExpectingDomainLiteralClose

        // addTagWarnings
        if (_lexer.IsNextToken(SColon))
            _warnings.Add(76);
        if (_lexer.IsNextToken(SIpv6Tag))
        {
            var clone = _lexer.Clone();
            clone.MoveNext();
            if (clone.IsNextToken(SDoubleColon))
                _warnings.Add(76);
        }

        var ipv6Tag = false;
        var addressLiteral = new StringBuilder();
        do
        {
            if (_lexer.Current.IsA(CNul))
                return false;
            if (_lexer.Current.Type is Invalid or CDel or SLf or SBackslash)
                _warnings.Add(71); // ObsoleteDTEXT
            if (_lexer.IsNextTokenAny(SOpenBracket, SOpenBracket))
                return false;
            if (_lexer.IsNextTokenAny(SHtab, SSp, Crlf))
            {
                _warnings.Add(18);
                ParseFws(_warnings);
            }
            if (_lexer.IsNextToken(SCr))
                return false;
            if (_lexer.Current.IsA(SBackslash))
                return false; // UnusualElements
            if (_lexer.Current.IsA(SIpv6Tag))
                ipv6Tag = true;
            if (_lexer.Current.IsA(SCloseBracket))
                break;
            addressLiteral.Append(_lexer.Current.Value);
        }
        while (_lexer.MoveNext());

        var literal = addressLiteral.ToString().Replace("[", string.Empty, StringComparison.Ordinal);
        // checkIPV4Tag
        var ipv4 = Ipv4.Match(literal);
        if (ipv4.Success && literal.LastIndexOf(ipv4.Value, StringComparison.Ordinal) == 0)
        {
            _warnings.Add(12); // AddressLiteral
            return true;
        }
        literal = ConvertIpv4ToIpv6(literal);
        if (!ipv6Tag)
        {
            _warnings.Add(70); // DomainLiteral
            return true;
        }
        _warnings.Add(12);
        CheckIpv6Tag(literal);
        return true;
    }

    private static readonly Regex Ipv4 = new(@"\b(?:(?:25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9]?)\.){3}(?:25[0-5]|2[0-4][0-9]|[01]?[0-9][0-9]?)$",
        RegexOptions.CultureInvariant | RegexOptions.ECMAScript);

    private static readonly Regex Ipv6Group = new("^[0-9A-Fa-f]{0,4}$", RegexOptions.CultureInvariant);

    private static string ConvertIpv4ToIpv6(string literal)
    {
        var match = Ipv4.Match(literal);
        if (match.Success)
        {
            var index = literal.LastIndexOf(match.Value, StringComparison.Ordinal);
            if (index > 0)
                return literal[..index] + "0:0";
        }
        return literal;
    }

    private void CheckIpv6Tag(string literal)
    {
        var maxGroups = 8;
        if (_lexer.Previous.IsA(SColon))
            _warnings.Add(77);
        var ipv6 = literal.Length > 5 ? literal[5..] : string.Empty;
        var groups = ipv6.Split(':');
        if (groups.Any(g => !Ipv6Group.IsMatch(g)))
            _warnings.Add(74);
        var colons = ipv6.IndexOf("::", StringComparison.Ordinal);
        if (colons < 0)
        {
            if (groups.Length != maxGroups)
                _warnings.Add(72);
            return;
        }
        if (colons != ipv6.LastIndexOf("::", StringComparison.Ordinal))
        {
            _warnings.Add(73);
            return;
        }
        if (colons == 0 || colons == ipv6.Length - 2)
            maxGroups++;
        if (groups.Length > maxGroups)
            _warnings.Add(75);
        else if (groups.Length == maxGroups)
            _warnings.Add(13);
    }
}

/// <summary>
/// An approximation of ICU's <c>Spoofchecker</c> with <c>SINGLE_SCRIPT</c> (as checked against ICU 73): an address is
/// suspicious when its letters mix scripts (Common and Inherited characters ignored), except Latin with Han, Hiragana
/// and Katakana, with Han and Hangul, or with Han and Bopomofo. Scripts are found from Unicode blocks rather than ICU's
/// script property data, a documented difference.
/// </summary>
internal static class SpoofCheck
{
    internal static bool IsSuspicious(string value)
    {
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < value.Length; i += char.IsSurrogatePair(value, i) ? 2 : 1)
        {
            var codePoint = char.ConvertToUtf32(value, i);
            if (Script(codePoint) is { } script)
                scripts.Add(script);
        }
        if (scripts.Count <= 1)
            return false;
        // ICU allows Latin with the scripts of Japanese, Chinese (Bopomofo) and Korean writing.
        return !(scripts.IsSubsetOf(["Latn", "Hani", "Hira", "Kana"]) || scripts.IsSubsetOf(["Latn", "Hani", "Hang"])
            || scripts.IsSubsetOf(["Latn", "Hani", "Bopo"]));
    }

    private static string? Script(int c)
    {
        if (c < 0x41 || (c is > 0x5A and < 0x61) || (c is > 0x7A and < 0xAA))
            return null;
        if (c <= 0x024F || (c is >= 0x1E00 and <= 0x1EFF) || (c is >= 0x2C60 and <= 0x2C7F) || (c is >= 0xA720 and <= 0xA7FF) || (c is >= 0xFF21 and <= 0xFF5A))
            return c is 0xD7 or 0xF7 ? null : "Latn";
        if (c is >= 0x0300 and <= 0x036F || c is >= 0x1D400 and <= 0x1D7FF)
            return null; // combining marks (Inherited), mathematical alphanumerics (Common)
        if (c is >= 0x13A0 and <= 0x13FF || c is >= 0xAB70 and <= 0xABBF)
            return "Cher";
        if (c is >= 0x0370 and <= 0x03FF || c is >= 0x1F00 and <= 0x1FFF)
            return "Grek";
        if (c is >= 0x0400 and <= 0x052F || c is >= 0x2DE0 and <= 0x2DFF || c is >= 0xA640 and <= 0xA69F)
            return "Cyrl";
        if (c is >= 0x0530 and <= 0x058F)
            return "Armn";
        if (c is >= 0x0590 and <= 0x05FF)
            return "Hebr";
        if (c is >= 0x0600 and <= 0x06FF || c is >= 0x0750 and <= 0x077F)
            return "Arab";
        if (c is >= 0x0900 and <= 0x097F)
            return "Deva";
        if (c is >= 0x0E00 and <= 0x0E7F)
            return "Thai";
        if (c is >= 0x10A0 and <= 0x10FF)
            return "Geor";
        if (c is >= 0x3040 and <= 0x309F)
            return "Hira";
        if (c is >= 0x30A0 and <= 0x30FF)
            return "Kana";
        if (c is >= 0x3100 and <= 0x312F)
            return "Bopo";
        if (c is >= 0xAC00 and <= 0xD7AF || c is >= 0x1100 and <= 0x11FF)
            return "Hang";
        if (c is >= 0x4E00 and <= 0x9FFF || c is >= 0x3400 and <= 0x4DBF || c is >= 0x20000 and <= 0x2FFFF)
            return "Hani";
        var category = CharUnicodeInfo.GetUnicodeCategory(c);
        return category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.OtherLetter
            ? "Other:" + (c >> 7)
            : null;
    }
}
