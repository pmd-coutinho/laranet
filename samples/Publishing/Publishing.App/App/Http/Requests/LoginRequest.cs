using LaraNet.Core.Http;
using LaraNet.Core.Validation;

namespace Publishing.App.App.Http.Requests;

/// <summary>
/// The sign-in form. Bound from the form body on the web route, like any IFormRequest. Laravel's rules (M15), with
/// the <c>required</c> and <c>email</c> lines in the request's locale (M14).
/// </summary>
public sealed record LoginRequest(string Email, string Password, string? Remember = null) : IFormRequest
{
    /// <summary>M17 phase 2: the "remember me" box, read as Laravel's <c>$request-&gt;boolean('remember')</c>.</summary>
    public bool RememberMe => Remember is "1" or "true" or "on" or "yes";

    public RuleSet Rules() => new()
    {
        ["email"] = "bail|required|email",
        ["password"] = "required",
    };
}
