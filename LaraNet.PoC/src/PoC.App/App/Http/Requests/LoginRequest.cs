using LaraNet.Core.Http;
using LaraNet.Core.Validation;

namespace PoC.App.App.Http.Requests;

/// <summary>
/// The sign-in form. Bound from the form body on the web route, like any IFormRequest. Laravel's rules (M15), with
/// the <c>required</c> and <c>email</c> lines in the request's locale (M14).
/// </summary>
public sealed record LoginRequest(string Email, string Password) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["email"] = "bail|required|email",
        ["password"] = "required",
    };
}
