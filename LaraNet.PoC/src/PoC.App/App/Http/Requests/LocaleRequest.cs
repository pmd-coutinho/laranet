using LaraNet.Core.Localization;

namespace PoC.App.App.Http.Requests;

/// <summary>M14: the language switch in the layout. Only the app's locales are accepted (Laravel's <c>in</c> rule).</summary>
public sealed record LocaleRequest(string Locale) : ILocalizedFormRequest
{
    public static readonly string[] Supported = ["en", "pt"];

    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
        => Array.IndexOf(Supported, Locale) < 0 ? new() { ["locale"] = [messages.Get("in", "locale")] } : null;
}
