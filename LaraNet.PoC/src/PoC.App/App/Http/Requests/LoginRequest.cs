using LaraNet.Core.Localization;

namespace PoC.App.App.Http.Requests;

/// <summary>
/// The sign-in form. Bound from the form body on the web route, like any IFormRequest. Its messages are Laravel's
/// <c>required</c> and <c>email</c> lines, in the request's locale (M14).
/// </summary>
public sealed record LoginRequest(string Email, string Password) : ILocalizedFormRequest
{
    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Email))
            (errors ??= new())["email"] = [messages.Get("required", "email")];
        else if (Email.Length > 254 || !Email.Contains('@'))
            (errors ??= new())["email"] = [messages.Get("email", "email")];
        if (string.IsNullOrEmpty(Password))
            (errors ??= new())["password"] = [messages.Get("required", "password")];
        return errors;
    }
}
