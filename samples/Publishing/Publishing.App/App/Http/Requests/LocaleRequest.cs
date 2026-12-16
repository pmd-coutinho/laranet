using LaraNet.Core.Http;
using LaraNet.Core.Validation;

namespace Publishing.App.App.Http.Requests;

/// <summary>M14: the language switch in the layout. Only the app's locales are accepted (Laravel's <c>in</c> rule, M15).</summary>
public sealed record LocaleRequest(string Locale) : IFormRequest
{
    public static readonly string[] Supported = ["en", "pt"];

    public RuleSet Rules() => new()
    {
        ["locale"] = ["required", Rule.In(Supported)],
    };
}
