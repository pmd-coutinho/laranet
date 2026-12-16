using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Publishing.Data;

namespace Publishing.App.App.Http.Requests;

/// <summary>
/// The draft form (M15): Laravel rules with the publishing API's messages, which live in <c>validation.json</c> as
/// <c>custom.{field}.{rule}</c> lines, so they follow the request's locale (M14).
/// </summary>
public sealed record CreateDraftRequest(string Slug, string Title, string Body)
    : CreatePostRequest(Slug, Title, Body), IFormRequest
{
    // The API's error order: title, body, then slug.
    public RuleSet Rules() => new()
    {
        ["title"] = DraftRules.Title,
        ["body"] = DraftRules.Body,
        ["slug"] = ["bail", "required", "max:160", "regex:/^[a-z0-9]+(?:-[a-z0-9]+)*$/D"],
    };

    public void PrepareForValidation(ValidationArray data) => DraftRules.EmptyWhitespace(data, "title", "slug");

    // The base record's hand-written checks are for the hosts without LaraNet's validator (the benchmark baselines).
    Dictionary<string, string[]>? IFormRequest.Validate() => null;
}

/// <summary>The title and body rules the create and update forms share.</summary>
internal static class DraftRules
{
    // PostgreSQL counts characters, as max:200 does (mb_strlen). bail keeps one message per field, as before.
    public const string Title = "bail|required|not_regex:/\\x00/|max:200";

    // An empty body is allowed; a missing one is not.
    public const string Body = "bail|present|not_regex:/\\x00/";

    // Laravel's TrimStrings middleware trims Unicode whitespace (Str::trim), so a title of spaces of any kind is
    // empty and fails required. Only a blank value is changed: the length limits apply to the text as sent.
    public static void EmptyWhitespace(ValidationArray data, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            if (data[key] is string text && text.Length > 0 && string.IsNullOrWhiteSpace(text))
                data.Set(key, string.Empty);
        }
    }
}
