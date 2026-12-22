using Xunit;

namespace LaraNet.Tests.Configuration;

/// <summary>
/// What PHP gives for <c>(bool) env('X', true)</c> when <c>X</c> is set to a raw value: Laravel's <c>Env::get</c> converts
/// <c>true</c>, <c>(true)</c>, <c>false</c>, <c>(false)</c>, <c>null</c>, <c>(null)</c>, <c>empty</c>, <c>(empty)</c> (any case) and strips one pair of
/// surrounding quotes; PHP then casts the result (so <c>off</c>, <c>no</c> and <c>"false"</c> with quotes are true; only
/// <c>false</c>, <c>null</c>, <c>""</c> and <c>"0"</c> are false). The rows were produced by PHP 8.4 with <c>illuminate/support</c> 12
/// (<c>Illuminate\Support\Env</c>), not written by hand.
/// </summary>
public static class PhpEnabledMatrix
{
    public static TheoryData<string, bool> Rows => new()
    {
        { "", false }, { "0", false }, { "1", true }, { "2", true },
        { "true", true }, { "TRUE", true }, { "True", true }, { "(true)", true },
        { "false", false }, { "FALSE", false }, { "(false)", false },
        { "off", true }, { "OFF", true }, { "no", true }, { "No", true }, { "yes", true }, { "on", true },
        { "null", false }, { "NULL", false }, { "(null)", false },
        { "empty", false }, { "(empty)", false },
        { "\"false\"", true }, { "\"0\"", false }, { "\"\"", false }, { "'false'", true },
        { "0.0", true }, { " ", true }, { "false ", true }, { " true", true }, { "abc", true }, { "-1", true }, { "00", true },
    };

    /// <summary>
    /// What LaraNet answers in <paramref name="environment"/>: PHP's answer, except that in <c>production</c> an ambiguous negative
    /// (<c>off</c>, <c>no</c>, <c>"false"</c> in quotes, <c>false </c>, ...), which PHP reads as on, keeps the feature off (and logs an error).
    /// </summary>
    public static bool Expected(string value, bool php, string environment)
        => php && !(string.Equals(environment, "production", StringComparison.OrdinalIgnoreCase) && LaraNet.Core.Configuration.Env.IsAmbiguousNegative(LaraNet.Core.Configuration.Env.Convert(value)));
}
