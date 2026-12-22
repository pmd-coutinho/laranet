using LaraNet.Core.Inertia;

namespace LaraNetVue.App.Http.InertiaPages;

[InertiaPage("Welcome")]
public sealed partial record WelcomePage
{
    public bool CanRegister { get; init; } = true;
}

[InertiaPage("Dashboard")]
public sealed partial record DashboardPage;

[InertiaPage("auth/Login")]
public sealed partial record LoginPage
{
    public string? Status { get; init; }
    public bool CanResetPassword { get; init; } = true;
    public bool CanRegister { get; init; } = true;
}

#if (!noRegister)
[InertiaPage("auth/Register")]
public sealed partial record RegisterPage;
#endif

[InertiaPage("auth/ForgotPassword")]
public sealed partial record ForgotPasswordPage
{
    public string? Status { get; init; }
}

[InertiaPage("auth/ResetPassword")]
public sealed partial record ResetPasswordPage
{
    public string Token { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
}

[InertiaPage("auth/VerifyEmail")]
public sealed partial record VerifyEmailPage
{
    public string? Status { get; init; }
}

[InertiaPage("auth/ConfirmPassword")]
public sealed partial record ConfirmPasswordPage;

#if (!noTwoFactor)
[InertiaPage("auth/TwoFactorChallenge")]
public sealed partial record TwoFactorChallengePage;
#endif

[InertiaPage("settings/Profile")]
public sealed partial record ProfileSettingsPage
{
    public bool MustVerifyEmail { get; init; } = true;
    public string? Status { get; init; }
}

[InertiaPage("settings/Security")]
public sealed partial record SecuritySettingsPage
{
    public bool CanManageTwoFactor { get; init; } = true;
    public bool RequiresConfirmation { get; init; } = true;
    public bool TwoFactorEnabled { get; init; }
}

[InertiaPage("settings/Appearance")]
public sealed partial record AppearanceSettingsPage;
