using System.Text.Json.Serialization;
using LaraNet.Core.Http;
using LaraNet.Core.Routing;
using LaraNet.Core.Validation;

namespace Publishing.App.App.Http.Requests;

// M17 phase 2: the forms of the starter pages, with Breeze's rules (M15). Password::defaults() is min:8. The forms
// that change an existing account (profile, password, delete) are validated in their controllers, which know the
// signed-in author (unique ignoring their own row; current_password through the session guard). A snake_case field
// needs both names: [FromQuery(Name)] for the HTML form (the Blade pages) and [JsonPropertyName] for JSON (the Vue pages).

/// <summary>Breeze's <c>RegisteredUserController::store</c> rules.</summary>
public sealed record RegisterRequest(
    string Name,
    string Email,
    string Password,
    [FromQuery(Name = "password_confirmation")] [property: JsonPropertyName("password_confirmation")] string? PasswordConfirmation) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["name"] = "required|string|max:120",
        ["email"] = "required|string|lowercase|email|max:200|unique:authors,email",
        ["password"] = "required|confirmed|min:8",
    };
}

/// <summary>Breeze's <c>PasswordResetLinkController::store</c>.</summary>
public sealed record ForgotPasswordRequest(string Email) : IFormRequest
{
    public RuleSet Rules() => new() { ["email"] = "required|email" };
}

/// <summary>Breeze's <c>NewPasswordController::store</c>.</summary>
public sealed record ResetPasswordRequest(
    string Token,
    string Email,
    string Password,
    [FromQuery(Name = "password_confirmation")] [property: JsonPropertyName("password_confirmation")] string? PasswordConfirmation) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["token"] = "required",
        ["email"] = "required|email",
        ["password"] = "required|confirmed|min:8",
    };
}

/// <summary>The <c>?email=</c> of the reset link (<c>$request-&gt;email</c> in <c>NewPasswordController::create</c>).</summary>
public sealed record ResetPasswordQuery(string? Email);

/// <summary>Breeze's <c>ConfirmablePasswordController::store</c> (the guard checks the password).</summary>
public sealed record ConfirmPasswordRequest(string Password) : IFormRequest
{
    public RuleSet Rules() => new() { ["password"] = "required" };
}

/// <summary>
/// Breeze's <c>ProfileUpdateRequest</c>. Its <c>Rule::unique(User::class)-&gt;ignore($this-&gt;user()-&gt;id)</c> needs the
/// signed-in author, which a LaraNet form's rules cannot see: the controller checks it after these rules.
/// </summary>
public sealed record ProfileUpdateRequest(string Name, string Email) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["name"] = "required|string|max:120",
        ["email"] = "required|string|lowercase|email|max:200",
    };
}

/// <summary>Breeze's <c>PasswordController::update</c>: <c>current_password</c> asks the session guard (M17 phase 2).</summary>
public sealed record PasswordUpdateRequest(
    [FromQuery(Name = "current_password")] [property: JsonPropertyName("current_password")] string? CurrentPassword,
    string? Password,
    [FromQuery(Name = "password_confirmation")] [property: JsonPropertyName("password_confirmation")] string? PasswordConfirmation) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["current_password"] = "required|current_password",
        ["password"] = "required|min:8|confirmed",
    };
}

/// <summary>Breeze's <c>ProfileController::destroy</c>.</summary>
public sealed record DeleteAccountRequest(string? Password) : IFormRequest
{
    public RuleSet Rules() => new() { ["password"] = "required|current_password" };
}
