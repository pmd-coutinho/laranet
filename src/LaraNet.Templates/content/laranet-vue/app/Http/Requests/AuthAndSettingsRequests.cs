using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Validation;
using LaraNetVue.App.Models;

namespace LaraNetVue.App.Http.Requests;

/// <summary>Accepts JSON booleans as well as HTML checkbox form strings (<c>"on"</c>, <c>"true"</c>, <c>"1"</c>, <c>"yes"</c>).</summary>
public sealed class FlexibleBoolJsonConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False or JsonTokenType.Null => false,
        JsonTokenType.Number => reader.TryGetInt64(out var n) && n != 0,
        JsonTokenType.String => reader.GetString()?.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes",
        _ => throw new JsonException($"Unexpected token {reader.TokenType} when reading boolean."),
    };

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) => writer.WriteBooleanValue(value);
}

public sealed record LoginRequest(
    string Email,
    string Password,
    [property: JsonConverter(typeof(FlexibleBoolJsonConverter))] bool Remember = false) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["email"] = "required|string|email",
        ["password"] = "required|string",
    };
}

#if (!noRegister)
public sealed record RegisterRequest(
    string Name,
    string Email,
    string Password,
    [property: JsonPropertyName("password_confirmation")] string? PasswordConfirmation = null) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["name"] = "required|string|max:255",
        ["email"] = "required|string|lowercase|email|max:255|unique:users,email",
        ["password"] = "required|string|min:8|confirmed",
    };
}
#endif

public sealed record ForgotPasswordRequest(string Email) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["email"] = "required|email",
    };
}

public sealed record ResetPasswordRequest(
    string Token,
    string Email,
    string Password,
    [property: JsonPropertyName("password_confirmation")] string? PasswordConfirmation = null) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["token"] = "required|string",
        ["email"] = "required|email",
        ["password"] = "required|string|min:8|confirmed",
    };
}

public sealed record ConfirmPasswordRequest(string Password) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["password"] = "required|string",
    };
}

#if (!noTwoFactor)
public sealed record TwoFactorLoginRequest(
    string? Code = null,
    [property: JsonPropertyName("recovery_code")] string? RecoveryCode = null) : IFormRequest;

public sealed record ConfirmTwoFactorRequest(string Code) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["code"] = "required|string",
    };
}
#endif

public sealed record ProfileUpdateRequest(string Name, string Email) : IFormRequest
{
    public RuleSet? Rules(Request request)
    {
        var user = request.GetUser<User>();
        var emailRule = user is not null
            ? Rule.Unique("users", "email").Ignore(user.Id)
            : Rule.Unique("users", "email");
        return new RuleSet
        {
            ["name"] = "required|string|max:255",
            ["email"] = ["required", "string", "lowercase", "email", "max:255", emailRule],
        };
    }
}

public sealed record ProfileDeleteRequest(string Password) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["password"] = "required|current_password",
    };
}

public sealed record PasswordUpdateRequest(
    [property: JsonPropertyName("current_password")] string CurrentPassword,
    string Password,
    [property: JsonPropertyName("password_confirmation")] string? PasswordConfirmation = null) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["current_password"] = "required|current_password",
        ["password"] = "required|string|min:8|confirmed",
    };
}

public sealed record ResetPasswordQuery(string? Email = null);
