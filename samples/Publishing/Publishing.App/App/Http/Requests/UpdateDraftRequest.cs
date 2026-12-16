using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using Publishing.Data;

namespace Publishing.App.App.Http.Requests;

/// <summary>The draft edit form (M15): the create form's title and body rules.</summary>
public sealed record UpdateDraftRequest(string Title, string Body)
    : UpdatePostRequest(Title, Body), IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = DraftRules.Title,
        ["body"] = DraftRules.Body,
    };

    public void PrepareForValidation(ValidationArray data) => DraftRules.EmptyWhitespace(data, "title");

    Dictionary<string, string[]>? IFormRequest.Validate() => null;
}
