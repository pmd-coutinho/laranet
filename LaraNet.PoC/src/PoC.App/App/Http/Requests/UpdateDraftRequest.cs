using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using PoC.Data;

namespace PoC.App.App.Http.Requests;

/// <summary>The draft edit form: the JSON API's rules, with messages in the request's locale (M14).</summary>
public sealed record UpdateDraftRequest(string Title, string Body)
    : UpdatePostRequest(Title, Body), ILocalizedFormRequest
{
    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
        => Validate(DraftMessages.From(messages));
}
