using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using LaraNet.Core.Web;

namespace LaraNetVue.App.Http.Requests;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(LoginRequest))]
#if (!noRegister)
[JsonSerializable(typeof(RegisterRequest))]
#endif
[JsonSerializable(typeof(ForgotPasswordRequest))]
[JsonSerializable(typeof(ResetPasswordRequest))]
[JsonSerializable(typeof(ConfirmPasswordRequest))]
#if (!noTwoFactor)
[JsonSerializable(typeof(TwoFactorLoginRequest))]
[JsonSerializable(typeof(ConfirmTwoFactorRequest))]
#endif
[JsonSerializable(typeof(ProfileUpdateRequest))]
[JsonSerializable(typeof(ProfileDeleteRequest))]
[JsonSerializable(typeof(PasswordUpdateRequest))]
internal sealed partial class StarterKitRequestsJsonContext : JsonSerializerContext;

public static class RequestInputReader
{
    public static async ValueTask<T?> ReadAsync<T>(Request request, CancellationToken ct) where T : class
    {
        var contentType = request.Header("Content-Type") ?? "";
        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            var typeInfo = StarterKitRequestsJsonContext.Default.GetTypeInfo(typeof(T));
            if (typeInfo is null)
                return null;
            return await request.JsonAsync((JsonTypeInfo<T>)typeInfo, ct).ConfigureAwait(false);
        }

        var form = await FormBinding.TryReadAsync(request).ConfigureAwait(false);
        if (form is null)
            return null;

        string Get(string key) => form.TryGetValue(key, out var v) ? v.ToString() : "";
        string? GetOrNull(string key) => form.TryGetValue(key, out var v) && v.ToString() is { Length: > 0 } s ? s : null;
        bool GetBool(string key) => form.TryGetValue(key, out var v) && v.ToString() is "1" or "true" or "on" or "yes";

        object? result = typeof(T) switch
        {
            var t when t == typeof(LoginRequest) => new LoginRequest(Get("email"), Get("password"), GetBool("remember")),
#if (!noRegister)
            var t when t == typeof(RegisterRequest) => new RegisterRequest(Get("name"), Get("email"), Get("password"), GetOrNull("password_confirmation")),
#endif
            var t when t == typeof(ForgotPasswordRequest) => new ForgotPasswordRequest(Get("email")),
            var t when t == typeof(ResetPasswordRequest) => new ResetPasswordRequest(Get("token"), Get("email"), Get("password"), GetOrNull("password_confirmation")),
            var t when t == typeof(ConfirmPasswordRequest) => new ConfirmPasswordRequest(Get("password")),
#if (!noTwoFactor)
            var t when t == typeof(TwoFactorLoginRequest) => new TwoFactorLoginRequest(GetOrNull("code"), GetOrNull("recovery_code")),
            var t when t == typeof(ConfirmTwoFactorRequest) => new ConfirmTwoFactorRequest(Get("code")),
#endif
            var t when t == typeof(ProfileUpdateRequest) => new ProfileUpdateRequest(Get("name"), Get("email")),
            var t when t == typeof(ProfileDeleteRequest) => new ProfileDeleteRequest(Get("password")),
            var t when t == typeof(PasswordUpdateRequest) => new PasswordUpdateRequest(Get("current_password"), Get("password"), GetOrNull("password_confirmation")),
            _ => null,
        };
        return result as T;
    }
}
