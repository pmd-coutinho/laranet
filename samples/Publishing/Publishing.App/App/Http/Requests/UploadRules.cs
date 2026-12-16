using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation;
using Microsoft.AspNetCore.Http;

namespace Publishing.App.App.Http.Requests;

/// <summary>
/// The upload pages' rules (M15): the multipart form read as Laravel reads it, checked with <c>required|file</c>; the
/// message is the app's <c>custom.attachment.required</c> line in the request's locale.
/// </summary>
internal static class UploadRules
{
    private static readonly RuleSet Rules = new() { ["attachment"] = "required|file" };

    public static Dictionary<string, string[]>? Validate(Request request, IFormCollection form)
    {
        var validator = Validator.Make(FormValidationData.FromForm(form), Rules, translator: ValidationMessages.For(request), services: request.Services);
        return validator.Passes() ? null : validator.Errors.ToDictionary();
    }
}
