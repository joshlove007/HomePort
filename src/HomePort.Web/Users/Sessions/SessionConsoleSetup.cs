using HomePort.Web.Auth;

namespace HomePort.Web.Users;

internal static class SessionConsoleSetup
{
    /// <summary>The session console's pages need no services; it only records each new session's sign-in method.</summary>
    public static void AddHomePortSessionConsole(this WebApplicationBuilder builder) =>
        builder.SignInHooks().OnSignedIn(SessionConsole.RecordMethodAsync);
}
