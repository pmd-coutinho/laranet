using LaraNet.Core.Http;

namespace PoC.App.App.Http.Requests;

/// <summary>The sign-in form. Bound from the form body on the web route, like any IFormRequest.</summary>
public sealed record LoginRequest(string Email, string Password) : IFormRequest
{
    public Dictionary<string, string[]>? Validate()
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Email))
            (errors ??= new())["email"] = ["The email field is required."];
        else if (Email.Length > 254 || !Email.Contains('@'))
            (errors ??= new())["email"] = ["The email field must be a valid email address."];
        if (string.IsNullOrEmpty(Password))
            (errors ??= new())["password"] = ["The password field is required."];
        return errors;
    }
}
