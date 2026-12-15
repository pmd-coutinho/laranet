using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using PoC.Data;

namespace PoC.App.App.Http.Requests;

/// <summary>The draft form: the JSON API's rules, with messages in the request's locale (M14).</summary>
public sealed record CreateDraftRequest(string Slug, string Title, string Body)
    : CreatePostRequest(Slug, Title, Body), ILocalizedFormRequest
{
    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
        => Validate(DraftMessages.From(messages));
}

/// <summary>The draft rules' messages from validation.json: <c>custom.{field}.{rule}</c>, then Laravel's rule line.</summary>
internal static class DraftMessages
{
    public static Func<string, string, string, string> From(ValidationMessages messages)
        => (field, rule, english) => messages.Line("validation.custom." + field + "." + rule, rule, field, english);
}
