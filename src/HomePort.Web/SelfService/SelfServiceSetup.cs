namespace HomePort.Web.SelfService;

/// <summary>
/// Password reset by email (<see cref="PasswordRecovery"/>) and self-registration (<see cref="Registration"/>). The
/// pages are <c>Components/Portal/RecoverPassword.razor</c>, <c>ResetPassword.razor</c>, <c>Register.razor</c> and
/// <c>ConfirmRegistration.razor</c>; the settings page is <c>Components/Admin/SelfServicePage.razor</c>; the
/// Organizr-compatible <c>POST /api/v2/users/recover</c> is in <c>Compat/</c>. Needs <c>AddHomePortMail</c>.
/// </summary>
internal static class SelfServiceSetup
{
    public static void AddHomePortSelfService(this WebApplicationBuilder builder) =>
        builder.Services.AddSingleton<RequestLimits>();
}
